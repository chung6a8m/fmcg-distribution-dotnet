using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using Microsoft.Win32.SafeHandles;

internal static class Program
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
    private static IEnumerable<string> Aliases(string path)
    {
        if (path.Length == 0) yield break;
        yield return path;
        if (path.Length > 2 && path[1]==':')
        {
            var buffer=new StringBuilder(32768);
            if (QueryDosDeviceW(path[..2], buffer, buffer.Capacity)>0)
                yield return buffer.ToString().Split('\0')[0]+path[2..];
        }
    }
    private sealed record OpenRow(int Sequence, int Pid, string StartUtc, string Family, uint CreateOptions, uint ShareAccess,
        uint CreateDisposition, uint FileAttributes, uint? DesiredAccess, string? EndUtc, uint? NtStatus);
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
    private sealed class Pairer
    {
        public readonly List<OpenRow> Rows = [];
        private readonly Dictionary<ulong,int> pending = [];
        public int Collisions, Overflow;
        public void Start(ulong irp,int pid,DateTime utc,string family,uint options,uint share,uint disposition,uint attributes)
        {
            Invalidate(irp);
            if (irp==0 || Rows.Count>=512) {Overflow++;return;}
            pending.Add(irp,Rows.Count);
            Rows.Add(new(Rows.Count+1,pid,Utc(utc),family,options,share,disposition,attributes,null,null,null));
        }
        public void Invalidate(ulong irp) { if(pending.Remove(irp)) Collisions++; }
        public void End(ulong irp,DateTime utc,uint status)
        {
            if(!pending.Remove(irp,out int index))return;
            var row=Rows[index];
            if(utc.ToUniversalTime()<DateTime.Parse(row.StartUtc,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind))
            {Collisions++;return;}
            Rows[index]=row with {EndUtc=Utc(utc),NtStatus=status};
        }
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
        Console.WriteLine("REL755B4 projection and correlation selftest PASS");return 0;
    }
    public static int Main(string[] args)
    {
        if(args.SequenceEqual(new[]{"--selftest"})) return SelfTest();
        string nonce=Env("REL755B4_CAPTURE_NONCE"), dir=Env("REL755B4_CAPTURE_DIR"), arm=Env("REL755B4_ARM");
        string logical=Env("REL755B4_LOGICAL"),direct=Env("REL755B4_DIRECT"),resolved=Env("REL755B4_RESOLVED");
        if (!OperatingSystem.IsWindows() || Env("GITHUB_ACTIONS")!="true" || Env("RUNNER_ENVIRONMENT")!="github-hosted" ||
            Env("GITHUB_REPOSITORY")!="chung6a8m/fmcg-distribution-dotnet" || Env("GITHUB_EVENT_NAME")!="pull_request" ||
            Env("GITHUB_JOB")!="sample" || Env("GITHUB_HEAD_REF")!="test/rel755b4-native-file-io" ||
            Env("GITHUB_BASE_REF")!="test/rel755b3-early-engine-startup" ||
            Env("PR_BASE_SHA")!="6c15673eb2111f714d908299196fe142fbe715c1" ||
            Env("REL755B4_EXPERIMENT")!="DISPOSABLE_HOSTED_VM_ONLY" ||
            !Regex.IsMatch(nonce,"^[a-f0-9]{32}$") || arm is not ("control" or "instance-mount") ||
            Env("REL755B4_ITERATION") is not ("1" or "2")) return 2;
        var expected=Path.Combine(Path.GetFullPath(Env("RUNNER_TEMP")),"rel755b4-trace-"+nonce);
        if (!string.Equals(expected,Path.GetFullPath(dir),StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(dir) || (File.GetAttributes(dir)&System.IO.FileAttributes.ReparsePoint)!=0 ||
            !logical.Equals(Path.Combine(Env("LOCALAPPDATA"),@"Microsoft\Microsoft SQL Server Local DB\Instances\MSSQLLocalDB"),StringComparison.OrdinalIgnoreCase) ||
            !Leaf(direct).Equals("MSSQLLocalDB",StringComparison.OrdinalIgnoreCase)) return 2;
        int session=Process.GetCurrentProcess().SessionId, ownPid=Environment.ProcessId;
        var roots=Aliases(logical).Concat(Aliases(direct)).Concat(Aliases(resolved)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string canary=Path.Combine(dir,"canary.probe");
        var canaryPaths=Aliases(canary).Select(Norm).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var captureStart=DateTime.UtcNow;
        var engines=new Dictionary<int,Engine>(); var held=new Dictionary<(int,DateTime),Held>();
        var pairer=new Pairer(); var canaryPair=new Pairer();
        var captureLock=new object(); using var cancel=new CancellationTokenSource();
        int outside=0,engineOverflow=0,holdOverflow=0;
        int? lost=null,sourceLost=null,hresult=null; bool armed=false,stopped=false,drained=false,stopSeen=false;
        string? bootEnd=null; DateTime? readyAt=null;
        Task? polling=null,consumer=null;
        string status="UNAVAILABLE", stage="SESSION_CREATE"; string? errorStage=null,errorKind=null;
        try
        {
            string sessionName="REL755B4-"+nonce;
            using var trace=new TraceEventSession(sessionName, TraceEventSessionOptions.Create|TraceEventSessionOptions.NoRestartOnCreate);
            trace.StopOnDispose=true;
            trace.BufferSizeMB=64;
            // In pinned TraceEvent, accessing Source starts a regular session.
            // EnableKernelProvider must be FIRST; otherwise it throws on IsValidSession.
            stage="ENABLE_KERNEL";
            trace.EnableKernelProvider(KernelTraceEventParser.Keywords.Process|KernelTraceEventParser.Keywords.Thread|
                    KernelTraceEventParser.Keywords.FileIO|KernelTraceEventParser.Keywords.FileIOInit|KernelTraceEventParser.Keywords.DiskFileIO);
            stage="ATTACH_SOURCE";
            var source=trace.Source;
            var kernel=source.Kernel;
            kernel.ProcessStart += d =>
            {
                if(d.SessionID!=session || !Leaf(d.KernelImageFileName).Equals("sqlservr.exe",StringComparison.OrdinalIgnoreCase))return;
                lock(captureLock)
                {
                    if(engines.Count>=16 || engines.ContainsKey(d.ProcessID)) {engineOverflow++;return;}
                    engines.Add(d.ProcessID,new(d.ProcessID,d.TimeStamp.ToUniversalTime(),d.ParentID,(ulong)d.UniqueProcessKey));
                }
            };
            kernel.ProcessStop += d =>
            {
                lock(captureLock)
                {
                    if(engines.TryGetValue(d.ProcessID,out var e) && d.SessionID==session &&
                       (ulong)d.UniqueProcessKey==e.Key && d.TimeStamp.ToUniversalTime()>=e.Start)
                    {e.Stop=d.TimeStamp.ToUniversalTime();e.EtwExit=unchecked((uint)d.ExitStatus);}
                }
            };
            kernel.FileIOCreate += d =>
            {
                lock(captureLock)
                {
                    ulong irp=(ulong)d.IrpPtr;
                    if(d.ProcessID==ownPid && canaryPaths.Contains(Norm(d.FileName)))
                    {
                        pairer.Invalidate(irp);
                        canaryPair.Start(irp,ownPid,d.TimeStamp,"CANARY",(uint)d.CreateOptions,(uint)d.ShareAccess,(uint)d.CreateDisposition,(uint)d.FileAttributes);
                        return;
                    }
                    canaryPair.Invalidate(irp);
                    if(!engines.TryGetValue(d.ProcessID,out var e) || d.TimeStamp.ToUniversalTime()<e.Start ||
                       (e.Stop is DateTime end && d.TimeStamp.ToUniversalTime()>end))
                    {pairer.Invalidate(irp);return;}
                    var family=Family(d.FileName,roots);
                    if(family is null){outside++;pairer.Invalidate(irp);return;}
                    pairer.Start(irp,d.ProcessID,d.TimeStamp,family,(uint)d.CreateOptions,(uint)d.ShareAccess,(uint)d.CreateDisposition,(uint)d.FileAttributes);
                }
            };
            kernel.FileIOOperationEnd += d =>
            {
                lock(captureLock)
                {
                    ulong irp=(ulong)d.IrpPtr;uint nt=unchecked((uint)d.NtStatus);
                    pairer.End(irp,d.TimeStamp,nt);canaryPair.End(irp,d.TimeStamp,nt);
                }
            };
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
                                lock(captureLock)
                                {
                                    if(held.ContainsKey((h.Pid,h.Creation)))h.Dispose();
                                    else if(held.Count>=16){h.Dispose();holdOverflow++;}
                                    else held.Add((h.Pid,h.Creation),h);
                                }
                            } catch (InvalidOperationException) {} catch (ArgumentException) {}
                        }
                        cancel.Token.WaitHandle.WaitOne(30);
                    }
                });
                // No raw ETL. Canary is a new empty file in the private collector
                // directory, before bootstrap. Its own PID/path is separately scoped.
                using(var marker=new FileStream(canary,FileMode.CreateNew,FileAccess.Write,FileShare.ReadWrite)){}
                var canaryWatch=Stopwatch.StartNew();
                while(canaryWatch.ElapsedMilliseconds<12000 && !consumer.IsCompleted)
                {
                    lock(captureLock) armed=canaryPair.Rows.Any(r=>r.NtStatus==0);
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
                var receipt=new {schema="REL755B4_NATIVE_IO_V1",nonce,arm,iteration=int.Parse(Env("REL755B4_ITERATION"),CultureInfo.InvariantCulture),
                    sourceHeadSha=Env("REL75_SOURCE_SHA"),workflowSha=Env("GITHUB_SHA"),runId=Env("GITHUB_RUN_ID"),runAttempt=Env("GITHUB_RUN_ATTEMPT"),
                    status,hresult,errorStage,errorKind,sessionId=session,captureStartUtc=Utc(captureStart),readyUtc=readyAt is DateTime ready?Utc(ready):null,
                    bootstrapEndUtc=bootEnd,captureEndUtc=Utc(DateTime.UtcNow),armed,stopSeen,stopped,drained,eventsLost=lost,sourceEventsLost=sourceLost,
                    canaryPaired=canaryPair.Rows.Any(r=>r.NtStatus==0),canaryCollisions=canaryPair.Collisions,
                    engineOverflow,holdOverflow,openOverflow=pairer.Overflow,irpCollisions=pairer.Collisions,outsideScopeCreates=outside,
                    engines=engineRows,opens=pairer.Rows.ToArray(),desiredAccessAvailable=false};
                // Never serialize paths, raw ETW, IRP addresses, process keys or command lines.
                using(var f=new FileStream(Path.Combine(dir,"native.json"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    JsonSerializer.Serialize(f,receipt,Json);
                foreach(var h in held.Values)h.Dispose();
            }
        }
        return status=="OK"?0:1;
    }
}
