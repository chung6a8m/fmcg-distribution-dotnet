using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    private static readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        "master.mdf","mastlog.ldf","model.mdf","modellog.ldf","msdbdata.mdf","msdblog.ldf",
        "model_msdbdata.mdf","model_msdblog.ldf","model_replicatedmaster.mdf","model_replicatedmaster.ldf",
        "tempdb.mdf","templog.ldf","error.log","error1.log","error2.log"
    };
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";
    private static void Require(bool value) { if (!value) throw new InvalidOperationException("BOUNDARY"); }
    private static string Utc(DateTime t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Leaf(string s) => s[(s.LastIndexOf('\\') + 1)..];
    private static string Norm(string s)
    {
        if (s.StartsWith(@"\\?\GLOBALROOT\", StringComparison.OrdinalIgnoreCase))
            return s[14..].TrimEnd('\\');
        if (s.StartsWith(@"\GLOBAL??\", StringComparison.OrdinalIgnoreCase))
            return s[10..].TrimEnd('\\');
        if (s.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) || s.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
            return s[4..].TrimEnd('\\');
        return s.TrimEnd('\\');
    }
    internal static string? Family(string path, IEnumerable<string> roots)
    {
        string n = Norm(path);
        foreach (var r0 in roots)
        {
            string r = Norm(r0);
            if (r.Length == 0) continue;
            if (n.Equals(r, StringComparison.OrdinalIgnoreCase)) return "INSTANCE";
            if (!n.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) continue;
            string tail = n[(r.Length + 1)..];
            if (tail.Contains('\\') || tail is "." or "..") return null;
            return Files.Contains(tail) ? tail.ToLowerInvariant() : "OTHER_IN_INSTANCE";
        }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError=true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint timeout);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool ProcessIdToSessionId(int pid, out uint session);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)] private static extern uint QueryDosDeviceW(string name, StringBuilder path, int size);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder path,uint size,uint flags);
    private static string Final(SafeFileHandle h,uint form)
    {
        var b=new StringBuilder(32768);
        uint n=GetFinalPathNameByHandleW(h,b,(uint)b.Capacity,form);
        if(n==0 || n>=b.Capacity) throw new InvalidOperationException("ALIAS_RESOLUTION");
        return b.ToString();
    }
    private sealed record Resolved(string Anchor,string Suffix,string Dos,string Guid,string Device);
    private static Resolved Resolve(string path)
    {
        string anchor=Path.GetFullPath(path),suffix="";
        while(!Directory.Exists(anchor))
        {
            suffix="\\"+Leaf(anchor)+suffix;
            anchor=Path.GetDirectoryName(anchor) ?? throw new InvalidOperationException("ALIAS_ANCESTOR");
        }
        using var h=CreateFileW(anchor,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        if(h.IsInvalid) throw new InvalidOperationException("ALIAS_HANDLE");
        var result=new Resolved(anchor,suffix,Final(h,0),Final(h,1),Final(h,2));
        Require(Form(result.Guid)=="GUID" && Form(result.Device)=="DEVICE" && Form(result.Dos)=="DOS");
        return result;
    }
    private static string Append(string root,string suffix)=>root.TrimEnd('\\')+suffix;
    private static string Form(string path)
    {
        var n=Norm(path);
        if(n.StartsWith(@"\Device\",StringComparison.OrdinalIgnoreCase)) return "DEVICE";
        if(Regex.IsMatch(n,@"^Volume\{[0-9a-fA-F-]{36}\}(\\|$)",RegexOptions.IgnoreCase))return "GUID";
        if(n.Length>=2 && char.IsAsciiLetter(n[0]) && n[1]==':' && (n.Length==2 || n[2]=='\\'))return "DOS";
        return "OTHER";
    }
    private static IEnumerable<string> Aliases(string path)
    {
        if (path.Length == 0) yield break;
        yield return path;
        if (OperatingSystem.IsWindows() && path.Length > 2 && path[1]==':')
        {
            var buffer=new StringBuilder(32768);
            if (QueryDosDeviceW(path[..2], buffer, buffer.Capacity)>0)
                yield return buffer.ToString().Split('\0')[0]+path[2..];
        }
    }
    private static IEnumerable<string> ResolvedAliases(Resolved r,string extra)
    {
        foreach(var p in Aliases(Append(r.Anchor,extra)))yield return p;
        yield return Append(r.Dos,extra);
        yield return Append(r.Guid,extra);
        yield return Append(r.Device,extra);
    }
    private static string OutsideFamily(string path)
    {
        string leaf=Leaf(Norm(path));
        return Files.Contains(leaf)?leaf.ToLowerInvariant():"OTHER";
    }
    private sealed record OpenRow(int Sequence, int Pid, string StartUtc, string Family, uint CreateOptions, uint ShareAccess,
        uint CreateDisposition, uint FileAttributes, uint? DesiredAccess, string? EndUtc, uint? NtStatus, string PathForm);
    private sealed record Engine(int Pid, DateTime Start, int ParentPid, ulong Key)
    {
        public DateTime? Stop {get;set;}
        public uint? EtwExit {get;set;}
    }
    private sealed class Held(int pid, DateTime creation, SafeProcessHandle handle) : IDisposable
    {
        public int Pid {get;} = pid;
        public DateTime Creation {get;} = creation;
        public SafeProcessHandle Handle {get;} = handle;
        public TokenObservation? Token {get;set;}
        public RestrictionQuery Restriction {get;set;} = new("NOT_QUERIED",null,null,null,"PROCESS_NOT_LIVE");
        public DateTime LastSample {get;set;}
        public List<CpuThreadSample> Samples {get;} = [];
        public int SampleDiscarded {get;set;}
        public void AddSample(CpuThreadSample sample) { if(Samples.Count==128){Samples.RemoveAt(0);SampleDiscarded++;} Samples.Add(sample); }
        public void Dispose() => Handle.Dispose();
    }
    private sealed record ExitWitness(int Pid, string CreationUtc, string Status, uint? ExitCode, string? ExitUtc, int? Win32);
    private static Held? TryHold(int pid,int session)
    {
        // Query limited information + synchronize only. No process-memory access,
        // suspend, terminate, debug or token impersonation.
        SafeProcessHandle h=OpenProcess(0x00101000,false,pid);
        if (h.IsInvalid) {h.Dispose();return null;}
        var name=new StringBuilder(32768);int size=name.Capacity;
        if (!GetProcessTimes(h,out long c,out _,out _,out _) ||
            !ProcessIdToSessionId(pid,out uint s) || s!=session ||
            !QueryFullProcessImageNameW(h,0,name,ref size) ||
            !Leaf(name.ToString()).Equals("sqlservr.exe",StringComparison.OrdinalIgnoreCase))
        { h.Dispose(); return null; }
        return new Held(pid,DateTime.FromFileTimeUtc(c),h);
    }
    private static ExitWitness Witness(Held h)
    {
        uint wait=WaitForSingleObject(h.Handle,0);
        if (wait==258) return new(h.Pid,Utc(h.Creation),"RUNNING",null,null,null);
        if (wait!=0) return new(h.Pid,Utc(h.Creation),"UNAVAILABLE",null,null,Marshal.GetLastWin32Error());
        if (!GetExitCodeProcess(h.Handle,out uint code)) return new(h.Pid,Utc(h.Creation),"UNAVAILABLE",null,null,Marshal.GetLastWin32Error());
        if (!GetProcessTimes(h.Handle,out long created,out long exited,out _,out _) || DateTime.FromFileTimeUtc(created)!=h.Creation || exited<=0)
            return new(h.Pid,Utc(h.Creation),"UNAVAILABLE",null,null,null);
        return new(h.Pid,Utc(h.Creation),"EXITED",code,Utc(DateTime.FromFileTimeUtc(exited)),null);
    }

    // Only one pending request per kernel IRP. Any observed reuse before an
    // end invalidates the old match; OperationEnd's PID is not assumed to be
    // the initiating process. The pointer itself is never serialized.
    private sealed class Bucket(int pid,string family)
    {
        public int Pid=pid, Started, Paired, Retained;
        public string Family=family;
        public readonly Dictionary<uint,int> Statuses=[];
    }
    private sealed record Pending(Bucket Bucket,DateTime Start,int? Index);
    private sealed class Pairer
    {
        public const int PerBucket=32;
        public readonly List<OpenRow> Rows = [];
        private readonly Dictionary<ulong,Pending> pending = [];
        private readonly Dictionary<(int,string),Bucket> buckets=[];
        public int Collisions, Overflow;
        public void Start(ulong irp,int pid,DateTime utc,string family,uint options,uint share,uint disposition,uint attributes,string form="DOS")
        {
            Invalidate(irp);
            if(!buckets.TryGetValue((pid,family),out var b))
            {
                if(buckets.Count>=272){Overflow++;return;}
                buckets.Add((pid,family),b=new(pid,family));
            }
            b.Started++;
            int? index=null;
            if(b.Retained<PerBucket)
            {
                index=Rows.Count;b.Retained++;
                Rows.Add(new(Rows.Count+1,pid,Utc(utc),family,options,share,disposition,attributes,null,null,null,form));
            }
            if(irp==0 || pending.Count>=4096){Overflow++;return;}
            pending.Add(irp,new(b,utc.ToUniversalTime(),index));
        }
        public void Invalidate(ulong irp) { if(pending.Remove(irp)) Collisions++; }
        public void End(ulong irp,DateTime utc,uint status)
        {
            if(!pending.Remove(irp,out var p))return;
            if(utc.ToUniversalTime()<p.Start){Collisions++;return;}
            p.Bucket.Paired++;
            if(p.Bucket.Statuses.TryGetValue(status,out int count)) p.Bucket.Statuses[status]=count+1;
            else if(p.Bucket.Statuses.Count<32)p.Bucket.Statuses.Add(status,1);
            else Overflow++;
            if(p.Index is int index) Rows[index]=Rows[index] with {EndUtc=Utc(utc),NtStatus=status};
        }
        public object[] Coverage()=>buckets.Values.Select(b=>(object)new {
            pid=b.Pid,family=b.Family,started=b.Started,paired=b.Paired,retained=b.Retained,
            omitted=b.Started-b.Retained,unpaired=b.Started-b.Paired,
            statuses=b.Statuses.OrderBy(x=>x.Key).Select(x=>new {ntStatus=x.Key,count=x.Value}).ToArray()
        }).ToArray();
    }
    private static int SelfTest()
    {
        Require(Family(@"C:\a\Instances\MSSQLLocalDB\MASTER.MDF", new[]{@"C:\a\Instances\MSSQLLocalDB"})=="master.mdf");
        Require(Family(@"C:\a\Instances\MSSQLLocalDBevil\master.mdf", new[]{@"C:\a\Instances\MSSQLLocalDB"}) is null);
        Require(Family(@"C:\a\Instances\MSSQLLocalDB\..\master.mdf",new[]{@"C:\a\Instances\MSSQLLocalDB"}) is null);
        Require(Family(@"\??\D:\MSSQLLocalDB\error.log",new[]{@"D:\MSSQLLocalDB"})=="error.log");
        var p=new Pairer();var t=DateTime.UtcNow;
        p.Start(1,10,t,"master.mdf",3,4,1,0);p.End(1,t.AddMilliseconds(1),0xc0000022);
        Require(p.Rows[0].NtStatus==0xc0000022 && p.Rows[0].DesiredAccess is null);
        p.Start(2,10,t,"error.log",1,2,1,0);p.Invalidate(2);p.End(2,t,0);
        Require(p.Rows[1].NtStatus is null && p.Collisions==1);
        p.Start(3,10,t,"mastlog.ldf",0,0,0,0);p.End(3,t.AddMilliseconds(-1),0);
        Require(p.Rows[2].NtStatus is null && p.Collisions==2);
        Require(Form(@"\\?\D:\")=="DOS" && Form(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\")=="GUID");
        var aliases=new[]{@"C:\mount\MSSQLLocalDB",@"D:\MSSQLLocalDB",@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\MSSQLLocalDB",@"\Device\HarddiskVolume42\MSSQLLocalDB"};
        Require(Family(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\MSSQLLocalDB\master.mdf",aliases)=="master.mdf");
        Require(Family(@"\\?\GLOBALROOT\Device\HarddiskVolume42\MSSQLLocalDB\master.mdf",aliases)=="master.mdf");
        Require(Family(@"\Device\HarddiskVolume420\MSSQLLocalDB\master.mdf",aliases) is null);
        Require(OutsideFamily(@"C:\private\master.mdf")=="master.mdf" && OutsideFamily(@"C:\private\secret.txt")=="OTHER");
        var q=new Pairer();
        for(ulong i=1;i<=2001;i++){q.Start(i,10,t,"OTHER_IN_INSTANCE",0,0,0,0);q.End(i,t,0);}
        q.Start(3000,10,t,"master.mdf",0,0,0,0,"DEVICE");q.End(3000,t,0xc0000022);
        q.Start(3001,11,t,"master.mdf",0,0,0,0);q.End(3001,t,0);
        Require(q.Rows.Count==34 && q.Overflow==0 && q.Collisions==0 && q.Rows[^2].NtStatus==0xc0000022);
        using(var doc=JsonDocument.Parse(JsonSerializer.Serialize(q.Coverage(),Json)))
        {var b=doc.RootElement[0];Require(b.GetProperty("started").GetInt32()==2001 && b.GetProperty("paired").GetInt32()==2001 && b.GetProperty("omitted").GetInt32()==1969);}
        Prelog.SelfTest();
        StartupWitness.SelfTest();
        TailWitness.SelfTest();
        Console.WriteLine("REL755B8 alias, bounded coverage and correlation selftest PASS");return 0;
    }
    public static int Main(string[] args)
    {
        if(args.SequenceEqual(new[]{"--selftest"})) return SelfTest();
        string nonce=Env("REL755B8_CAPTURE_NONCE"), dir=Env("REL755B8_CAPTURE_DIR"), arm=Env("REL755B8_ARM");
        string logical=Env("REL755B8_LOGICAL"),direct=Env("REL755B8_DIRECT"),resolved=Env("REL755B8_RESOLVED");
        if (!OperatingSystem.IsWindows() || Env("GITHUB_ACTIONS")!="true" || Env("RUNNER_ENVIRONMENT")!="github-hosted" ||
            Env("GITHUB_REPOSITORY")!="chung6a8m/fmcg-distribution-dotnet" || Env("GITHUB_EVENT_NAME")!="pull_request" ||
            Env("GITHUB_JOB")!="sample" || Env("GITHUB_HEAD_REF")!="test/rel755b8-startup-tail" ||
            Env("GITHUB_BASE_REF")!="test/rel755b7-startup-attribution" ||
            Env("PR_BASE_SHA")!="eea240c3d6d4547814eb1b6d9a86cff54eab67ff" ||
            Env("REL755B8_EXPERIMENT")!="DISPOSABLE_HOSTED_VM_ONLY" ||
            !Regex.IsMatch(nonce,"^[a-f0-9]{32}$") || arm is not ("control" or "instance-mount") ||
            Env("REL755B8_ITERATION") is not ("1" or "2")) return 2;
        var expected=Path.Combine(Path.GetFullPath(Env("RUNNER_TEMP")),"rel755b8-trace-"+nonce);
        if (!string.Equals(expected,Path.GetFullPath(dir),StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(dir) || (File.GetAttributes(dir)&System.IO.FileAttributes.ReparsePoint)!=0 ||
            !logical.Equals(Path.Combine(Env("LOCALAPPDATA"),@"Microsoft\Microsoft SQL Server Local DB\Instances\MSSQLLocalDB"),StringComparison.OrdinalIgnoreCase) ||
            !Leaf(direct).Equals("MSSQLLocalDB",StringComparison.OrdinalIgnoreCase)) return 2;
        int session=Process.GetCurrentProcess().SessionId, ownPid=Environment.ProcessId;
        // Resolve only verified existing parents (never create the cold instance).
        // For an absent control parent use its nearest existing ancestor and append
        // the exact missing suffix. Mount must resolve its exact parent on both routes.
        string logicalParent=Path.GetDirectoryName(logical)!;
        string directParent=Path.GetDirectoryName(direct)!;
        var lp=Resolve(logicalParent);var dp=Resolve(directParent);
        bool exactParent=lp.Suffix=="" && dp.Suffix=="";
        Require(lp.Suffix.Equals(dp.Suffix,StringComparison.OrdinalIgnoreCase) &&
            Norm(lp.Guid).Equals(Norm(dp.Guid),StringComparison.OrdinalIgnoreCase) &&
            Norm(lp.Device).Equals(Norm(dp.Device),StringComparison.OrdinalIgnoreCase) &&
            (arm=="control" || exactParent));
        var roots=Aliases(logical).Concat(Aliases(direct)).Concat(Aliases(resolved))
            .Concat(ResolvedAliases(lp,lp.Suffix+"\\MSSQLLocalDB"))
            .Concat(ResolvedAliases(dp,dp.Suffix+"\\MSSQLLocalDB"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var markerRoutes=new[]{("LOGICAL",lp.Anchor),("DIRECT",dp.Anchor),("GUID",dp.Guid)};
        var canaryPaths=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (label,_) in markerRoutes)
        {
            string suffix="\\rel755b8-"+nonce+"-"+label+".probe";
            foreach(var path in ResolvedAliases(lp,suffix).Concat(ResolvedAliases(dp,suffix)))
                canaryPaths[Norm(path)]=label;
        }
        string negativeSuffix="\\rel755b8-"+nonce+"-NEGATIVE.probe";
        foreach(var p in ResolvedAliases(lp,negativeSuffix).Concat(ResolvedAliases(dp,negativeSuffix)))
            canaryPaths[Norm(p)]="NEGATIVE";
        int? negativeWin32=null;
        var captureStart=DateTime.UtcNow;
        Require(int.TryParse(Env("REL755B8_LAUNCHER_PID"),out int launcherPid) && launcherPid>0 && launcherPid!=ownPid);
        using(var launcher=Process.GetProcessById(launcherPid)) Require(launcher.SessionId==session);
        var startup=new StartupWitness();
        string? launcherUser=null;
        using(var launcherHandle=OpenProcess(0x1000,false,launcherPid))
            if(!launcherHandle.IsInvalid)launcherUser=ReadTokenUser(launcherHandle);
        var prelog=new Prelog(launcherPid,ownPid,captureStart,roots,lp,dp,startup);
        var engines=new Dictionary<int,Engine>(); var held=new Dictionary<(int,DateTime),Held>();
        var pairer=new Pairer(); var canaryPair=new Pairer();
        var captureLock=new object(); using var cancel=new CancellationTokenSource();
        int outside=0,engineOverflow=0,holdOverflow=0;
        var outsideBuckets=new Dictionary<(int Pid,string Family,string Form),int>();
        int? lost=null,sourceLost=null,hresult=null; bool armed=false,stopped=false,drained=false,stopSeen=false;
        string? bootEnd=null; DateTime? readyAt=null;
        Task? polling=null,consumer=null;
        string status="UNAVAILABLE", stage="SESSION_CREATE"; string? errorStage=null,errorKind=null;
        try
        {
            string sessionName="REL755B8-"+nonce;
            using var trace=new TraceEventSession(sessionName, TraceEventSessionOptions.Create|TraceEventSessionOptions.NoRestartOnCreate);
            trace.StopOnDispose=true;
            trace.BufferSizeMB=128; // Additional image/registry events; keep event-loss counters.
            // In pinned TraceEvent, accessing Source starts a regular session.
            // EnableKernelProvider must be FIRST; otherwise it throws on IsValidSession.
            stage="ENABLE_KERNEL";
            trace.EnableKernelProvider(KernelTraceEventParser.Keywords.Process|KernelTraceEventParser.Keywords.Thread|
                    KernelTraceEventParser.Keywords.FileIO|KernelTraceEventParser.Keywords.FileIOInit|KernelTraceEventParser.Keywords.DiskFileIO|
                    KernelTraceEventParser.Keywords.ImageLoad|KernelTraceEventParser.Keywords.Registry);
            stage="ATTACH_SOURCE";
            var source=trace.Source;
            var kernel=source.Kernel;
            kernel.ProcessStart += d =>
            {
                if(d.SessionID!=session)return;
                lock(captureLock)
                {
                    prelog.ProcessStart(d.ProcessID,d.ParentID,(ulong)d.UniqueProcessKey,d.TimeStamp,Leaf(d.KernelImageFileName));
                    if(!Leaf(d.KernelImageFileName).Equals("sqlservr.exe",StringComparison.OrdinalIgnoreCase))return;
                    if(engines.Count>=16 || engines.ContainsKey(d.ProcessID)) {engineOverflow++;return;}
                    engines.Add(d.ProcessID,new(d.ProcessID,d.TimeStamp.ToUniversalTime(),d.ParentID,(ulong)d.UniqueProcessKey));
                }
            };
            kernel.ProcessStop += d =>
            {
                lock(captureLock)
                {
                    if(d.SessionID==session)prelog.ProcessStop(d.ProcessID,(ulong)d.UniqueProcessKey,d.TimeStamp,unchecked((uint)d.ExitStatus));
                    if(engines.TryGetValue(d.ProcessID,out var e) && d.SessionID==session &&
                       (ulong)d.UniqueProcessKey==e.Key && d.TimeStamp.ToUniversalTime()>=e.Start)
                    {e.Stop=d.TimeStamp.ToUniversalTime();e.EtwExit=unchecked((uint)d.ExitStatus);startup.Tail.EndProcess(d.ProcessID);}
                }
            };
            kernel.ImageLoad += d => { lock(captureLock) if(prelog.IsEngine(d.ProcessID,d.TimeStamp))startup.Image(d.ProcessID,d.TimeStamp,d.FileName); };
            void ObserveRegistry(RegistryTraceData d,string op)
            {
                lock(captureLock)
                {
                    if(prelog.IsEngine(d.ProcessID,d.TimeStamp))startup.Registry(d,op);
                    if(d.ProcessID==ownPid)startup.RegistryCanary(d,op);
                }
            }
            kernel.RegistryOpen += d => ObserveRegistry(d,"OPEN");
            kernel.RegistryQuery += d => ObserveRegistry(d,"QUERY");
            kernel.RegistryQueryValue += d => ObserveRegistry(d,"QUERY_VALUE");
            kernel.RegistryEnumerateKey += d => ObserveRegistry(d,"ENUM_KEY");
            kernel.RegistryEnumerateValueKey += d => ObserveRegistry(d,"ENUM_VALUE");
            kernel.RegistryQueryMultipleValue += d => ObserveRegistry(d,"QUERY_MULTIPLE");
            kernel.RegistryCreate += d => { lock(captureLock) if(prelog.IsEngine(d.ProcessID,d.TimeStamp))startup.RegistryLifecycle(d,"CREATE"); };
            kernel.RegistryClose += d => { lock(captureLock) { if(prelog.IsEngine(d.ProcessID,d.TimeStamp))startup.RegistryLifecycle(d,"CLOSE"); if(d.ProcessID==ownPid)startup.RegistryCanary(d,"CLOSE"); } };
            kernel.RegistryDelete += d => { lock(captureLock) if(prelog.IsEngine(d.ProcessID,d.TimeStamp))startup.RegistryLifecycle(d,"DELETE"); };
            kernel.RegistryKCBDelete += d => { lock(captureLock) startup.RegistryLifecycle(d,"KCB_DELETE"); };
            kernel.FileIOCreate += d =>
            {
                lock(captureLock)
                {
                    ulong irp=(ulong)d.IrpPtr;
                    prelog.Create(d);
                    if(d.ProcessID==ownPid && canaryPaths.TryGetValue(Norm(d.FileName),out var label))
                    {
                        pairer.Invalidate(irp);
                        canaryPair.Start(irp,ownPid,d.TimeStamp,label,(uint)d.CreateOptions,(uint)d.ShareAccess,(uint)d.CreateDisposition,(uint)d.FileAttributes,Form(d.FileName));
                        return;
                    }
                    canaryPair.Invalidate(irp);
                    if(!engines.TryGetValue(d.ProcessID,out var e) || d.TimeStamp.ToUniversalTime()<e.Start ||
                       (e.Stop is DateTime end && d.TimeStamp.ToUniversalTime()>end))
                    {pairer.Invalidate(irp);return;}
                    var family=Family(d.FileName,roots);
                    if(family is null){outside++;var key=(d.ProcessID,OutsideFamily(d.FileName),Form(d.FileName));outsideBuckets[key]=outsideBuckets.GetValueOrDefault(key)+1;pairer.Invalidate(irp);return;}
                    pairer.Start(irp,d.ProcessID,d.TimeStamp,family,(uint)d.CreateOptions,(uint)d.ShareAccess,(uint)d.CreateDisposition,(uint)d.FileAttributes,Form(d.FileName));
                }
            };
            kernel.FileIOOperationEnd += d =>
            {
                lock(captureLock)
                {
                    ulong irp=(ulong)d.IrpPtr;uint nt=unchecked((uint)d.NtStatus);
                    prelog.End(irp,d.TimeStamp,nt);
                    pairer.End(irp,d.TimeStamp,nt);canaryPair.End(irp,d.TimeStamp,nt);
                }
            };
            // FileKey is a name key, NOT the FileObject pointer. Bridge only via
            // read/write events exposing both and a completed successful Create.
            kernel.FileIORead += d => { lock(captureLock) prelog.Bridge(d); };
            kernel.FileIOWrite += d => { lock(captureLock) prelog.Bridge(d); };
            kernel.FileIOClose += d => { lock(captureLock) prelog.Close((ulong)d.IrpPtr,(ulong)d.FileObject); };
            kernel.FileIOCleanup += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            kernel.FileIOFlush += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            kernel.FileIOSetInfo += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            kernel.FileIOQueryInfo += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            kernel.FileIODelete += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            kernel.FileIORename += d => { lock(captureLock) prelog.Invalidate((ulong)d.IrpPtr); };
            try
            {
                stage="PROCESS_CONSUMER";
                consumer=Task.Run(()=>source.Process());
                stage="POLL_AND_CANARY";
                polling=Task.Run(()=>{
                    while(!cancel.IsCancellationRequested)
                    {
                        foreach(var p in Process.GetProcessesByName("sqlservr"))
                        using(p)
                        {
                            try
                            {
                                var h=TryHold(p.Id,session);if(h is null)continue;
                                if(h.Creation<captureStart) {h.Dispose();continue;}
                                Held? target=null;
                                lock(captureLock)
                                {
                                    if(held.TryGetValue((h.Pid,h.Creation),out target))h.Dispose();
                                    else if(held.Count>=16){h.Dispose();holdOverflow++;}
                                    else {h.Token=ObserveToken(h,launcherUser);held.Add((h.Pid,h.Creation),h);target=h;}
                                }
                                // Expensive thread enumeration stays outside the ETW callback lock.
                                if(target is not null && DateTime.UtcNow-target.LastSample>=TimeSpan.FromMilliseconds(250))
                                {
                                    target.LastSample=DateTime.UtcNow;
                                    var sample=ObserveCpuThreads(target,p);
                                    lock(captureLock)target.AddSample(sample);
                                }
                            } catch (InvalidOperationException) {} catch (ArgumentException) {}
                        }
                        cancel.Token.WaitHandle.WaitOne(30);
                    }
                });
                // Each canary is CreateNew, empty, delete-on-close, on the
                // resolved route volume; never inside MSSQLLocalDB. Distinct names
                // prove logical, direct and GUID requests separately. Observed ETW
                // form may differ from the input spelling (TraceEvent normalization).
                foreach(var (label,anchor) in markerRoutes)
                {
                    string marker=Append(anchor,"\\rel755b8-"+nonce+"-"+label+".probe");
                    using(var f=new FileStream(marker,FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete,4096,FileOptions.DeleteOnClose))
                    {
                        var expectedGuid=Norm(Append(dp.Guid,"\\rel755b8-"+nonce+"-"+label+".probe"));
                        Require(Norm(Final(f.SafeFileHandle,1)).Equals(expectedGuid,StringComparison.OrdinalIgnoreCase));
                        Require(Norm(Final(f.SafeFileHandle,2)).Equals(Norm(Append(dp.Device,"\\rel755b8-"+nonce+"-"+label+".probe")),StringComparison.OrdinalIgnoreCase));
                    }
                }
                // OPEN_EXISTING, read-only, nonce-owned missing path: no cold
                // instance or file creation. A missing ETW pair is an observed
                // coverage gap, never manufactured from Win32 error 2.
                string missing=Append(dp.Anchor,negativeSuffix);
                Require(!File.Exists(missing) && !Directory.Exists(missing));
                using(var h=CreateFileW(missing,0,7,IntPtr.Zero,3,0,IntPtr.Zero))
                {
                    int error=Marshal.GetLastWin32Error();
                    Require(h.IsInvalid && error==2);
                    negativeWin32=error;
                }
                // Known-key read-only canary before readiness; do not persist key/value text.
                lock(captureLock)startup.Tail.BeginCanary(DateTime.UtcNow);
                bool registryRead=false;
                try
                {
                    using var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion",false);
                    registryRead=key?.GetValue("CurrentBuildNumber") is string;
                }
                catch(SystemException) {}
                finally { lock(captureLock)startup.Tail.EndCanary(DateTime.UtcNow,registryRead); }
                var canaryWatch=Stopwatch.StartNew();
                while(canaryWatch.ElapsedMilliseconds<12000 && !consumer.IsCompleted)
                {
                    lock(captureLock) armed=markerRoutes.All(x=>canaryPair.Rows.Any(r=>r.Family==x.Item1 && r.NtStatus==0));
                    if(armed)break;
                    Thread.Sleep(50);
                }
                if(armed)
                {
                    stage="CAPTURE_WINDOW";
                    readyAt=DateTime.UtcNow;
                    using(var f=new FileStream(Path.Combine(dir,"ready.tmp"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    using(var w=new StreamWriter(f,new UTF8Encoding(false)))w.Write(nonce);
                    File.Move(Path.Combine(dir,"ready.tmp"),Path.Combine(dir,"ready"));
                    var watch=Stopwatch.StartNew();
                    while(watch.ElapsedMilliseconds<85000 && !consumer.IsCompleted)
                    {
                        if(File.Exists(Path.Combine(dir,"stop")))
                        {
                            var raw=File.ReadAllText(Path.Combine(dir,"stop"));
                            if(DateTime.TryParseExact(raw,"O",CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind,out var bt))
                            {bootEnd=Utc(bt);stopSeen=true;break;}
                            if(raw=="NOT_RUN"){stopSeen=true;break;}
                        }
                        Thread.Sleep(50);
                    }
                }
            }
            catch (Exception ex) {errorStage=stage;errorKind=ex.GetType().Name;hresult=ex.HResult;throw;}
            finally
            {
                if (errorStage is null && !armed) errorStage=stage;
                stage="STOP_AND_DRAIN";
                cancel.Cancel();
                if(polling is not null && !polling.Wait(3000))throw new InvalidOperationException("POLL_TIMEOUT");
                try {lost=trace.EventsLost;} catch {lost=null;}
                stopped=trace.Stop();
                if(consumer is not null && consumer.Wait(5000)) {drained=true;sourceLost=source.EventsLost;}
            }
            status=armed && stopSeen && stopped && drained && lost==0 && sourceLost==0 && engineOverflow==0 &&
                holdOverflow==0 && pairer.Overflow==0 && pairer.Collisions==0 ? "OK":"PARTIAL";
        }
        catch(Exception ex){hresult ??= ex.HResult;errorStage ??= stage;errorKind ??= ex.GetType().Name;status="UNAVAILABLE";}
        finally
        {
            cancel.Cancel();
            // Never read mutable collections concurrently with an unfinished observer.
            if(polling is not null && !polling.IsCompleted) {try {polling.Wait(1000);} catch {}}
            lock(captureLock)
            {
                var engineRows=engines.Values.Select(e=>{
                    var matches=held.Values.Where(h=>h.Pid==e.Pid && Math.Abs((h.Creation-e.Start).TotalMilliseconds)<=500).ToArray();
                    var witness=matches.Length==1 ? Witness(matches[0]):null;
                    return new {pid=e.Pid,startUtc=Utc(e.Start),parentPid=e.ParentPid,stopUtc=e.Stop is DateTime stop?Utc(stop):null,
                        etwExitStatus=e.EtwExit,handleMatchCount=matches.Length,handle=witness};
                }).OrderBy(e=>e.startUtc).ToArray();
                var tailReceipt=startup.Tail.Receipt(engines.Values,held.Values);
                var receipt=new {schema="REL755B8_NATIVE_IO_V1",nonce,arm,iteration=int.Parse(Env("REL755B8_ITERATION"),CultureInfo.InvariantCulture),
                    sourceHeadSha=Env("REL75_SOURCE_SHA"),workflowSha=Env("GITHUB_SHA"),runId=Env("GITHUB_RUN_ID"),runAttempt=Env("GITHUB_RUN_ATTEMPT"),
                    status,hresult,errorStage,errorKind,sessionId=session,captureStartUtc=Utc(captureStart),readyUtc=readyAt is DateTime ready?Utc(ready):null,
                    bootstrapEndUtc=bootEnd,captureEndUtc=Utc(DateTime.UtcNow),armed,stopSeen,stopped,drained,eventsLost=lost,sourceEventsLost=sourceLost,
                    canaryPaired=markerRoutes.All(x=>canaryPair.Rows.Any(r=>r.Family==x.Item1 && r.NtStatus==0)),canaryCollisions=canaryPair.Collisions,
                    routeCanaryAnchor=exactParent?"EXACT_PARENT":"ANCESTOR",aliasForms=roots.Select(Form).Distinct().Order().ToArray(),
                    routeCanaries=markerRoutes.Select(x=>new {requested=x.Item1,paired=canaryPair.Rows.Any(r=>r.Family==x.Item1 && r.NtStatus==0),observedForms=canaryPair.Rows.Where(r=>r.Family==x.Item1 && r.NtStatus==0).Select(r=>r.PathForm).Distinct().Order().ToArray()}).ToArray(),
                    prelog=prelog.Receipt(negativeWin32,canaryPair.Rows.Where(r=>r.Family=="NEGATIVE").Select(r=>new {r.PathForm,r.StartUtc,r.EndUtc,r.NtStatus}).ToArray(),canaryPair.Overflow),
                    startup=startup.Receipt(engines.Values.Select(e=>{
                        var matches=held.Values.Where(h=>h.Pid==e.Pid&&Math.Abs((h.Creation-e.Start).TotalMilliseconds)<=500).ToArray();
                        return matches.Length==1?matches[0].Token:null;
                    }).Where(t=>t is not null).ToArray()),
                    tail=tailReceipt,engineOverflow,holdOverflow,openOverflow=pairer.Overflow,irpCollisions=pairer.Collisions,outsideScopeCreates=outside,
                    engines=engineRows,opens=pairer.Rows.ToArray(),coverage=pairer.Coverage(),outsideFamilies=outsideBuckets.Select(x=>new {pid=x.Key.Pid,family=x.Key.Family,pathForm=x.Key.Form,count=x.Value}).ToArray(),desiredAccessAvailable=false};
                // Never serialize paths, raw ETW, IRP addresses, process keys or command lines.
                using(var f=new FileStream(Path.Combine(dir,"native.json"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    JsonSerializer.Serialize(f,receipt,Json);
                foreach(var h in held.Values)h.Dispose();
            }
        }
        return status=="OK"?0:1;
    }
}
