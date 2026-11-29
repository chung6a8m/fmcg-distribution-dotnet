using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    // TokenHasRestrictions (class 21): filtered-token flag, not an effective-thread access check.
    private sealed record RestrictionQuery(string Status,uint? Value,int? Win32,int? ReturnedBytes,string Reason);
    private static RestrictionQuery ReadRestriction(SafeAccessTokenHandle token)
    {
        bool ok=GetTokenInformation(token,21,out uint value,4,out int returned);
        int error=ok?0:Marshal.GetLastWin32Error();
        if(!ok)return new("WIN32_ERROR",null,error,returned,"TOKEN_HAS_RESTRICTIONS");
        if(returned!=4||value>1)return new("UNEXPECTED_VALUE",null,null,returned,"TOKEN_HAS_RESTRICTIONS");
        return new("OK",value,null,returned,"TOKEN_HAS_RESTRICTIONS");
    }
    private sealed record CpuThreadSample(string SampledUtc,string CpuStatus,int? CpuWin32,long? Kernel100ns,long? User100ns,
        string ThreadStatus,int ThreadCount,Dictionary<int,int> States,Dictionary<int,int> WaitReasons,int UnknownStates,int UnknownWaitReasons);
    private static CpuThreadSample ObserveCpuThreads(Held h,Process? process)
    {
        string at=Utc(DateTime.UtcNow);
        CpuThreadSample row=new(at,"UNAVAILABLE",null,null,null,"NOT_SAMPLED",0,[],[],0,0);
        if(!GetProcessTimes(h.Handle,out long created,out long exited,out long kernel,out long user))
            return row with {CpuWin32=Marshal.GetLastWin32Error()};
        if(DateTime.FromFileTimeUtc(created)!=h.Creation||kernel<0||user<0)return row with {CpuStatus="IDENTITY_OR_VALUE_MISMATCH"};
        row=row with {CpuStatus="OK",Kernel100ns=kernel,User100ns=user};
        if(process is null)return row;
        if(exited>0||WaitForSingleObject(h.Handle,0)!=258)return row with {ThreadStatus="EXITED_OR_UNAVAILABLE"};
        int count=0,unknownStates=0,unknownWaits=0;bool partial=false;
        var states=new Dictionary<int,int>();var waits=new Dictionary<int,int>();
        try
        {
            if(process.Id!=h.Pid)return row with {ThreadStatus="IDENTITY_MISMATCH"};
            foreach(ProcessThread thread in process.Threads)
            using(thread)
            {
                if(count==512){partial=true;break;}
                count++;
                System.Diagnostics.ThreadState state;
                try{state=thread.ThreadState;}
                catch(SystemException){unknownStates++;continue;}
                if(!Enum.IsDefined(state)){unknownStates++;continue;}
                int code=(int)state;states[code]=states.GetValueOrDefault(code)+1;
                if(state!=System.Diagnostics.ThreadState.Wait)continue;
                try
                {
                    var reason=thread.WaitReason;
                    if(!Enum.IsDefined(reason)){unknownWaits++;continue;}
                    int key=(int)reason;waits[key]=waits.GetValueOrDefault(key)+1;
                }
                catch(SystemException){unknownWaits++;}
            }
        }
        catch(SystemException){partial=true;}
        // A live retained handle before and after excludes PID reuse in the snapshot.
        if(WaitForSingleObject(h.Handle,0)!=258)return row with {ThreadStatus="EXIT_RACE"};
        return row with {ThreadStatus=partial||unknownStates>0||unknownWaits>0?"PARTIAL":"OK",
            ThreadCount=count,States=states,WaitReasons=waits,UnknownStates=unknownStates,UnknownWaitReasons=unknownWaits};
    }
    private sealed class TailWitness
    {
        private const int KeyCap=4096,EventCap=64;
        // Handles are in-memory hints only. TraceEvent KeyName may itself be state-resolved.
        private readonly Dictionary<(int Pid,ulong Handle),string> keys=[];
        private readonly Dictionary<(int Pid,string Operation,string Category,uint? NtStatus,string Resolution),int> resolutions=[];
        private sealed record EventRow(DateTime At,string Kind,string Category,string Location,string Operation,uint? NtStatus);
        private sealed class TailRows {public int Total;public List<EventRow> Rows=[];}
        private readonly Dictionary<int,TailRows> tails=[];
        private int keyOverflow,associationConflicts,resolutionOverflow;
        private DateTime? canaryBegin,canaryEnd,canaryOpen,canaryQuery;
        private bool? canaryRead;
        private readonly Dictionary<ulong,DateTime> canaryHandles=[];
        public void BeginCanary(DateTime time)=>canaryBegin=time.ToUniversalTime();
        public void EndCanary(DateTime time,bool read){canaryEnd=time.ToUniversalTime();canaryRead=read;}
        public bool CanaryWindow(DateTime time)=>canaryBegin is DateTime begin&&time.ToUniversalTime()>=begin&&
            (canaryEnd is not DateTime end||time.ToUniversalTime()<=end);
        public void CanaryEvent(DateTime time,ulong handle,string op,bool exact)
        {
            var t=time.ToUniversalTime();
            if(!CanaryWindow(t))return;
            if(op=="OPEN")
            {
                canaryHandles.Remove(handle);
                if(exact&&canaryHandles.Count<8)canaryHandles[handle]=t;
            }
            else if(op=="CLOSE")canaryHandles.Remove(handle);
            else if((op=="QUERY_VALUE"||op=="QUERY_MULTIPLE")&&canaryHandles.TryGetValue(handle,out var opened)&&t>=opened)
            {if(canaryQuery is null||t<canaryQuery.Value){canaryOpen=opened;canaryQuery=t;}}
        }
        public void Invalidate(int pid,ulong handle)=>keys.Remove((pid,handle));
        public void InvalidateKey(ulong handle)
        {foreach(var key in keys.Keys.Where(x=>x.Handle==handle).ToArray())keys.Remove(key);}
        public void EndProcess(int pid)
        {foreach(var key in keys.Keys.Where(x=>x.Pid==pid).ToArray())keys.Remove(key);}
        public (string Category,string Resolution) Resolve(int pid,ulong handle,string op,uint? status,string category)
        {
            var key=(pid,handle);
            if(op is "OPEN" or "CREATE")
            {
                if(handle!=0)
                {
                    keys.Remove(key);
                    if(status==0&&category!="UNKNOWN")
                    {
                        if(keys.Count<KeyCap)keys[key]=category;else keyOverflow++;
                    }
                }
            }
            else if(handle!=0&&keys.TryGetValue(key,out var known))
            {
                if(category=="UNKNOWN"&&status.HasValue)return(known,"HANDLE_ASSOCIATION");
                if(category!="UNKNOWN"&&category!=known){associationConflicts++;keys.Remove(key);}
            }
            return(category,category=="UNKNOWN"?"UNKNOWN":"PARSER_KEY_NAME");
        }
        public void Event(int pid,DateTime time,string kind,string category,string location,string op,uint? status)
        {
            if(!tails.TryGetValue(pid,out var bucket))tails.Add(pid,bucket=new());
            bucket.Total++;
            bucket.Rows.Add(new(time.ToUniversalTime(),kind,category,location,op,status));
            // Latest by event time, not delivery order; report omitted rows.
            if(bucket.Rows.Count>EventCap)
            {
                int min=0;for(int i=1;i<bucket.Rows.Count;i++)if(bucket.Rows[i].At<bucket.Rows[min].At)min=i;
                bucket.Rows.RemoveAt(min);
            }
        }
        public void Registry(int pid,DateTime time,string op,string category,uint? status,string resolution)
        {
            var key=(pid,op,category,status,resolution);
            if(resolutions.ContainsKey(key)||resolutions.Count<8192)resolutions[key]=resolutions.GetValueOrDefault(key)+1;
            else resolutionOverflow++;
            Event(pid,time,"REGISTRY",category,"UNKNOWN",op,status);
        }
        public object Receipt(IEnumerable<Engine> engines,IEnumerable<Held> handles)=>new
        {
            schema="REL755B8_TAIL_V1",keyOverflow,associationConflicts,resolutionOverflow,
            registryResolution=resolutions.Select(x=>new{pid=x.Key.Pid,operation=x.Key.Operation,category=x.Key.Category,ntStatus=x.Key.NtStatus,resolution=x.Key.Resolution,count=x.Value}).ToArray(),
            registryCanary=new{beginUtc=canaryBegin is DateTime b?Utc(b):null,endUtc=canaryEnd is DateTime e?Utc(e):null,readSucceeded=canaryRead,
                openUtc=canaryOpen is DateTime o?Utc(o):null,queryUtc=canaryQuery is DateTime q?Utc(q):null},
            orderedTails=tails.Select(x=>new{pid=x.Key,total=x.Value.Total,discarded=x.Value.Total-x.Value.Rows.Count,rows=x.Value.Rows.OrderBy(y=>y.At).ToArray()}).ToArray(),
            processes=engines.Select(e=>new {engine=e,matches=handles.Where(h=>h.Pid==e.Pid&&Math.Abs((h.Creation-e.Start).TotalMilliseconds)<=500).ToArray()})
                .Where(x=>x.matches.Length==1).Select(x=>{
                    var h=x.matches[0];return new{pid=h.Pid,creationUtc=Utc(h.Creation),sampleDiscarded=h.SampleDiscarded,samples=h.Samples.ToArray(),
                        finalCpu=ObserveCpuThreads(h,null),restrictionQuery=h.Restriction};
                }).ToArray(),
            accessAttributionComplete=false
        };
        public static void SelfTest()
        {
            var w=new TailWitness();
            Require(w.Resolve(1,10,"OPEN",0,"SQL_INSTALL")==("SQL_INSTALL","PARSER_KEY_NAME"));
            Require(w.Resolve(1,10,"QUERY",0,"UNKNOWN")==("SQL_INSTALL","HANDLE_ASSOCIATION"));
            Require(w.Resolve(2,10,"QUERY",0,"UNKNOWN")==("UNKNOWN","UNKNOWN"));
            w.Invalidate(1,10);Require(w.Resolve(1,10,"QUERY",0,"UNKNOWN")==("UNKNOWN","UNKNOWN"));
            w.Resolve(1,10,"OPEN",0,"USER");w.Resolve(1,10,"QUERY",0,"MACHINE_SOFTWARE");
            Require(w.associationConflicts==1&&w.Resolve(1,10,"QUERY",0,"UNKNOWN")==("UNKNOWN","UNKNOWN"));
            w.Resolve(1,10,"OPEN",0,"USER");w.InvalidateKey(10);
            Require(w.Resolve(1,10,"QUERY",0,"UNKNOWN")==("UNKNOWN","UNKNOWN"));
            w.Resolve(1,10,"OPEN",0xc0000034,"USER");Require(w.Resolve(1,10,"QUERY",0,"UNKNOWN")==("UNKNOWN","UNKNOWN"));
            var t=DateTime.UtcNow;
            for(int i=0;i<70;i++)w.Event(1,t.AddMilliseconds(i),"IMAGE","ntdll.dll","WINDOWS_SYSTEM","IMAGE_LOAD",null);
            w.Event(1,t.AddMilliseconds(-1),"IMAGE","ntdll.dll","WINDOWS_SYSTEM","IMAGE_LOAD",null);
            Require(w.tails[1].Total==71&&w.tails[1].Rows.Count==64&&w.tails[1].Rows.Min(x=>x.At)==t.AddMilliseconds(6));
            w.BeginCanary(t);w.CanaryEvent(t.AddMilliseconds(1),20,"OPEN",true);w.CanaryEvent(t.AddMilliseconds(2),21,"QUERY_VALUE",false);
            Require(w.canaryQuery is null);w.CanaryEvent(t.AddMilliseconds(3),20,"QUERY_VALUE",false);w.EndCanary(t.AddMilliseconds(4),true);
            Require(w.canaryQuery==t.AddMilliseconds(3)&&!w.CanaryWindow(t.AddMilliseconds(5)));
        }
    }
}
