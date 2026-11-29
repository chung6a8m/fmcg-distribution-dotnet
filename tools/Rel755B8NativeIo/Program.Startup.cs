using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    // Fixed vocabulary only. No raw filenames, paths, SID, keys, values,
    // stack, process memory or command line leaves the collector.
    private sealed record StartupOpen(int Pid,DateTime Start,string Scope,string Family,string Form,string Category,string Location,
        uint Options,uint Share,uint Disposition,uint Attributes);
    private sealed record TokenObservation(int Pid,string CreationUtc,string SampledUtc,string Status,bool? SameUserAsLauncher,
        uint? ElevationType,uint? Elevated,uint? Restricted,uint? AppContainer,uint? TokenType);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",SetLastError=true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,out uint value,int size,out int returned);
    private static uint? TokenUInt(SafeAccessTokenHandle token,int kind) =>
        GetTokenInformation(token,kind,out uint value,4,out int returned)&&returned==4?value:null;
    private static string? TokenUser(SafeAccessTokenHandle token)
    {
        if(!OperatingSystem.IsWindows())return null;
        try {using var identity=new WindowsIdentity(token.DangerousGetHandle());return identity.User?.Value;}
        catch(SystemException){return null;}
    }
    private static string? ReadTokenUser(SafeProcessHandle handle)
    {
        if(!OpenProcessToken(handle,8,out var token)){token?.Dispose();return null;}
        using(token)return TokenUser(token);
    }
    private static TokenObservation ObserveToken(Held h,string? launcherUser)
    {
        var now=DateTime.UtcNow;
        TokenObservation result=new(h.Pid,Utc(h.Creation),Utc(now),"UNAVAILABLE",null,null,null,null,null,null);
        if(WaitForSingleObject(h.Handle,0)!=258)return result;
        if(!OpenProcessToken(h.Handle,8,out var token))
        {
            int error=Marshal.GetLastWin32Error();token?.Dispose();
            h.Restriction=new("NOT_QUERIED",null,error,null,"OPEN_TOKEN_FAILED");return result;
        }
        using(token)
        {
            string? user=TokenUser(token);
            bool? same=user is null||launcherUser is null?null:user.Equals(launcherUser,StringComparison.Ordinal);
            uint? et=TokenUInt(token,18),e=TokenUInt(token,20),a=TokenUInt(token,29),t=TokenUInt(token,8);
            h.Restriction=ReadRestriction(token);
            uint? r=h.Restriction.Value;
            return result with {Status=same.HasValue&&et is >=1 and <=3&&e is <=1&&r is <=1&&a is <=1&&t is >=1 and <=2?"OK":"PARTIAL",
                SameUserAsLauncher=same,ElevationType=et,Elevated=e,Restricted=r,AppContainer=a,TokenType=t};
        }
    }
    private sealed class StartupWitness
    {
        private const int Cap=4096;
        public TailWitness Tail {get;}=new();
        private static readonly HashSet<string> KnownImages=new(StringComparer.OrdinalIgnoreCase)
            {"sqlservr.exe","sqllang.dll","sqlmin.dll","sqlos.dll","sqlboot.dll","sqlservr.dll","sqlncli11.dll",
             "ntdll.dll","kernel32.dll","kernelbase.dll","advapi32.dll","bcrypt.dll","crypt32.dll","msvcrt.dll",
             "ucrtbase.dll","vcruntime140.dll","msvcp140.dll","sechost.dll","rpcrt4.dll"};
        private sealed class Count(DateTime first,DateTime last)
        {
            public int N=1;
            public DateTime First=first,Last=last;
            public void Add(DateTime f,DateTime l){N++;if(f<First)First=f;if(l>Last)Last=l;}
        }
        private sealed class FileCount(DateTime create,DateTime end)
        {
            public int N=1;
            public DateTime FirstCreate=create,LastCreate=create,FirstEnd=end,LastEnd=end;
            public void Add(DateTime c,DateTime e){N++;if(c<FirstCreate)FirstCreate=c;if(c>LastCreate)LastCreate=c;if(e<FirstEnd)FirstEnd=e;if(e>LastEnd)LastEnd=e;}
        }
        private readonly Dictionary<(int Pid,string Scope,string Family,string Form,string Category,string Location,uint Status,uint Options,uint Share,uint Disposition,uint Attributes),FileCount> creates=[];
        private readonly Dictionary<(int Pid,string Category,string Location),Count> images=[];
        private readonly Dictionary<(int Pid,string Operation,string Category,uint? Status),Count> registry=[];
        private int overflow,registryUnsupported,imageUnclassified;
        private readonly string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        private readonly string programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        private readonly string programFilesX86=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        private static bool Under(string p,string root)=>root.Length>0&&(p.Equals(root,StringComparison.OrdinalIgnoreCase)||p.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase));
        private string Location(string path)
        {
            if(string.IsNullOrWhiteSpace(path))return "UNKNOWN";
            string n=Norm(path);
            if(windows.Length>0&&(Under(n,windows+"\\System32")||Under(n,windows+"\\SysWOW64")||Under(n,windows+"\\WinSxS")))return "WINDOWS_SYSTEM";
            if(Under(n,windows))return "WINDOWS";
            if((programFiles.Length>0&&Under(n,programFiles+"\\Microsoft SQL Server"))||(programFilesX86.Length>0&&Under(n,programFilesX86+"\\Microsoft SQL Server")))return "SQL_INSTALL";
            return Form(path)=="OTHER"?"UNKNOWN":"OTHER";
        }
        private static string Category(string? path)
        {
            if(string.IsNullOrWhiteSpace(path))return "UNKNOWN";
            string leaf=Leaf(Norm(path));
            if(KnownImages.Contains(leaf))return leaf.ToLowerInvariant();
            if(Files.Contains(leaf))return leaf.ToLowerInvariant();
            if(leaf.EndsWith(".dll",StringComparison.OrdinalIgnoreCase))return "DLL_OTHER";
            if(leaf.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))return "EXE_OTHER";
            if(leaf.EndsWith(".config",StringComparison.OrdinalIgnoreCase)||leaf.EndsWith(".ini",StringComparison.OrdinalIgnoreCase)||leaf.EndsWith(".xml",StringComparison.OrdinalIgnoreCase))return "CONFIG";
            if(leaf.EndsWith(".manifest",StringComparison.OrdinalIgnoreCase))return "MANIFEST";
            if(leaf.EndsWith(".mdf",StringComparison.OrdinalIgnoreCase)||leaf.EndsWith(".ldf",StringComparison.OrdinalIgnoreCase)||leaf.EndsWith(".ndf",StringComparison.OrdinalIgnoreCase))return "DB_OTHER";
            if(leaf.EndsWith(".log",StringComparison.OrdinalIgnoreCase))return "LOG_OTHER";
            return "OTHER";
        }
        private static string RegistryCategory(string? path)
        {
            if(string.IsNullOrWhiteSpace(path))return "UNKNOWN";
            if(Under(path,@"\REGISTRY\MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server")||Under(path,@"\REGISTRY\MACHINE\SOFTWARE\WOW6432Node\Microsoft\Microsoft SQL Server"))return "SQL_INSTALL";
            if(Under(path,@"\REGISTRY\MACHINE\SYSTEM"))return "MACHINE_SYSTEM";
            if(Under(path,@"\REGISTRY\MACHINE\SOFTWARE"))return "MACHINE_SOFTWARE";
            if(Under(path,@"\REGISTRY\USER"))return "USER";
            return Under(path,@"\REGISTRY\MACHINE")?"MACHINE_OTHER":"UNKNOWN";
        }
        public StartupOpen Describe(int pid,DateTime t,string path,string scope,string family,string form,uint options,uint share,uint disposition,uint attributes)=>
            new(pid,t.ToUniversalTime(),scope,family,form,Category(path),Location(path),options,share,disposition,attributes);
        public void Complete(StartupOpen x,DateTime end,uint status)
        {
            Tail.Event(x.Pid,end,"CREATE_END",x.Category,x.Location,"CREATE_END",status);
            var key=(x.Pid,x.Scope,x.Family,x.Form,x.Category,x.Location,status,x.Options,x.Share,x.Disposition,x.Attributes);
            if(creates.TryGetValue(key,out var b))b.Add(x.Start,end);
            else if(creates.Count<Cap)creates.Add(key,new(x.Start,end));
            else overflow++;
        }
        public void Image(int pid,DateTime t,string path)
        {
            var cat=Category(path);if(cat=="UNKNOWN")imageUnclassified++;
            var key=(pid,cat,Location(path));var time=t.ToUniversalTime();
            Tail.Event(pid,time,"IMAGE",cat,Location(path),"IMAGE_LOAD",null);
            if(images.TryGetValue(key,out var b))b.Add(time,time);
            else if(images.Count<Cap)images.Add(key,new(time,time));
            else overflow++;
        }
        // TraceEvent 3.1.21 RegistryTraceData.Status getter does not return
        // GetInt32At(8). Decode only known classic v2 payloads (Status at 8).
        // Unknown version or short payload is explicitly unsupported, not zero.
        private static uint? RegistryStatus(byte[] bytes,int version,bool classic)=>
            classic&&version==2&&bytes.Length>=20&&bytes.Length<=65536?BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8,4)):null;
        private static (uint? Status,ulong Handle,string Category) DecodeRegistry(RegistryTraceData d)
        {
            uint? status=null;ulong handle=0;string category="UNKNOWN";
            try
            {
                if(d.IsClassicProvider&&d.Version==2&&d.EventDataLength>=20&&d.EventDataLength<=65536)
                {
                    status=RegistryStatus(d.EventData(),d.Version,d.IsClassicProvider);
                    if(d.EventDataLength>=24)handle=(ulong)d.KeyHandle;
                }
            }
            catch(Exception){status=null;handle=0;}
            if(status.HasValue)
                try {category=RegistryCategory(d.KeyName);} catch(Exception) {}
            return(status,handle,category);
        }
        public void RegistryLifecycle(RegistryTraceData d,string op)
        {
            var x=DecodeRegistry(d);
            if(x.Handle==0)return;
            if(op=="KCB_DELETE")Tail.InvalidateKey(x.Handle);
            else if(op=="CREATE")Tail.Resolve(d.ProcessID,x.Handle,op,x.Status,x.Category);
            else Tail.Invalidate(d.ProcessID,x.Handle);
        }
        public void RegistryCanary(RegistryTraceData d,string op)
        {
            if(!Tail.CanaryWindow(d.TimeStamp))return;
            var x=DecodeRegistry(d);
            if(x.Handle==0||x.Status!=0)return;
            bool exact=false;
            if(op=="OPEN")
                try {exact=string.Equals(d.KeyName,@"\REGISTRY\MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",StringComparison.OrdinalIgnoreCase);} catch(Exception) {}
            Tail.CanaryEvent(d.TimeStamp,x.Handle,op,exact);
        }
        public void Registry(RegistryTraceData d,string op)
        {
            var x=DecodeRegistry(d);
            var (category,resolution)=Tail.Resolve(d.ProcessID,x.Handle,op,x.Status,x.Category);
            var status=x.Status;
            if(status is null)registryUnsupported++;
            var key=(d.ProcessID,op,category,status);var time=d.TimeStamp.ToUniversalTime();
            Tail.Registry(d.ProcessID,time,op,category,status,resolution);
            if(registry.TryGetValue(key,out var b))b.Add(time,time);
            else if(registry.Count<Cap)registry.Add(key,new(time,time));
            else overflow++;
        }
        public object Receipt(TokenObservation?[] tokens)=>new {
            schema="REL755B8_STARTUP_V1",overflow,registryUnsupported,imageUnclassified,
            desiredAccessAvailable=false,tokenScope="PRIMARY_TOKEN_SNAPSHOT_NOT_THREAD_TOKEN_OR_ACCESS_CHECK",
            fileGroups=creates.Select(x=>new {pid=x.Key.Pid,scope=x.Key.Scope,family=x.Key.Family,form=x.Key.Form,category=x.Key.Category,location=x.Key.Location,
                ntStatus=x.Key.Status,createOptions=x.Key.Options,shareAccess=x.Key.Share,createDisposition=x.Key.Disposition,fileAttributes=x.Key.Attributes,
                count=x.Value.N,firstCreateUtc=Utc(x.Value.FirstCreate),lastCreateUtc=Utc(x.Value.LastCreate),firstEndUtc=Utc(x.Value.FirstEnd),lastEndUtc=Utc(x.Value.LastEnd)}).ToArray(),
            imageGroups=images.Select(x=>new {pid=x.Key.Pid,category=x.Key.Category,location=x.Key.Location,count=x.Value.N,firstUtc=Utc(x.Value.First),lastUtc=Utc(x.Value.Last)}).ToArray(),
            registryGroups=registry.Select(x=>new {pid=x.Key.Pid,operation=x.Key.Operation,category=x.Key.Category,ntStatus=x.Key.Status,count=x.Value.N,firstUtc=Utc(x.Value.First),lastUtc=Utc(x.Value.Last)}).ToArray(),
            tokens
        };
        public static void SelfTest()
        {
            Require(Category(@"C:\private\secret.dll")=="DLL_OTHER"&&Category(@"C:\private\ntdll.dll")=="ntdll.dll");
            Require(Category(@"C:\private\customer.txt")=="OTHER"&&RegistryCategory(@"\REGISTRY\USER\secret")=="USER");
            Require(RegistryCategory(@"\REGISTRY\MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\secret")=="SQL_INSTALL");
            var bytes=new byte[32];BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8,4),0xc0000034);
            Require(RegistryStatus(bytes,2,true)==0xc0000034&&RegistryStatus(bytes,3,true) is null&&RegistryStatus(bytes[..10],2,true) is null);
            var w=new StartupWitness();var t=DateTime.UtcNow;
            var x=w.Describe(123,t,@"C:\secret\unknown.dll","OUTSIDE","OTHER","DOS",1,2,3,4);
            w.Complete(x,t.AddMilliseconds(1),0xc0000034);
            w.Complete(x with {Start=t.AddMilliseconds(2)},t.AddMilliseconds(3),0xc0000034);
            Require(w.creates.Count==1&&w.creates.Values.Single().N==2&&w.creates.Values.Single().LastEnd==t.AddMilliseconds(3));
        }
    }
}
