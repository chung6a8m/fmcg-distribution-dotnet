using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Positive arms are distinct from the retained W3C mismatch/recount slice.
// Each arm owns one persistent two-tenant session from W3A sale through closure.
internal sealed class B01E3W3DPositiveEvidence(DemoRun run,string folder,string root,string mode)
{
    internal sealed record Subject(string Tenant,Guid Trip,Guid Warehouse,Guid Sku,Guid Vehicle,
        Guid Right,Guid SaleSource,Guid AOrder,Guid ALine,Guid AConfirm,Guid ARight);
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    private readonly List<object> phases=[];
    private readonly List<object> clocks=[];
    private Subject[] subjects=[];
    private bool finished;
    private bool Mixed=>mode=="mixed";
    // The day bootstrap reuses truck A on day two. Choose the existing
    // separately assigned truck B for mixed so explicit opening is meaningful.
    private string SuccessorCode=>Mixed?"DEV-20261124-B":"DEV-20261124-A";

    internal async Task<App03DevHost> Execute(App03DevHost host,Subject[] input,
        Func<App03DevHost,DateOnly,bool,Task<(App03DevHost Host,DateTime Before,DateTime Published,DateTime Retry,DateTime SameDay)>> transition,
        CancellationToken ct)
    {
        subjects=input.OrderBy(x=>x.Tenant,StringComparer.Ordinal).ToArray();
        Require(subjects.Length==2 && subjects.Select(x=>x.Tenant).ToHashSet().SetEquals(DemoRun.Tenants),"two tenants");
        Require(subjects.All(x=>Mixed ? x.AOrder!=Guid.Empty && x.ALine!=Guid.Empty && x.AConfirm!=Guid.Empty && x.ARight!=Guid.Empty
            : x.AOrder==Guid.Empty && x.ALine==Guid.Empty && x.AConfirm==Guid.Empty && x.ARight==Guid.Empty),"mode A identity");
        var day=App03DayBootstrap.FirstDay;
        await All("day1-settle");
        await Shift("day1-cutoff",day,false);
        await All("day1-close");
        await Shift("nextday",day,true);
        if(Mixed)
        {
            await All("day2-deliver");
            await Shift("day2-cutoff",day.AddDays(1),false);
            await All("day2-close");
        }
        else await All("nextday-read");
        finished=true;
        return host;

        async Task All(string phase)
        {
            foreach(var s in subjects) await Phase(host,s,phase,ct);
        }

        async Task Shift(string name,DateOnly date,bool advanceDay)
        {
            var before=new Dictionary<string,JsonElement>();
            foreach(var s in subjects) before.Add(s.Tenant,await Snapshot(s,ct));
            var clock=await transition(host,date,advanceDay);
            host=clock.Host;
            DateTime expected=App03DayBootstrap.Clock(advanceDay?date.AddDays(1):date).AddHours(advanceDay?0:1);
            Require(clock.Published==expected && clock.Retry==expected && clock.SameDay==expected
                && clock.Before==App03DayBootstrap.Clock(date).AddHours(advanceDay?1:0),"durable clock");
            var after=new Dictionary<string,JsonElement>();
            foreach(var s in subjects) after.Add(s.Tenant,await Snapshot(s,ct));
            clocks.Add(new{name,beforeState=before,afterState=after,clock.Before,clock.Published,clock.Retry,clock.SameDay});
            if(!advanceDay)
                Require(subjects.All(s=>JsonElement.DeepEquals(before[s.Tenant],after[s.Tenant])),"cutoff changed business");
        }
    }

    private async Task Phase(App03DevHost host,Subject s,string phase,CancellationToken ct)
    {
        var peer=subjects.Single(x=>x.Tenant!=s.Tenant);
        var before=await Snapshot(s,ct);
        var peerBefore=await Snapshot(peer,ct);
        JsonElement browser=default;
        bool pass=false;
        object? replayProof=null;
        object? transferProof=null;
        var liveRevocations=new List<object>();
        string path=Directory.CreateDirectory(Path.Combine(folder,phase,s.Tenant)).FullName;
        try
        {
            var original=before.GetProperty("deliveries").EnumerateArray()
                .Single(x=>x.GetProperty("BusinessSourceId").GetGuid()==s.SaleSource);
            Guid successor=Guid.Empty;
            if(phase.StartsWith("day2",StringComparison.Ordinal)||phase=="nextday-read")
            {
                var target=before.GetProperty("trips").EnumerateArray().Single(x=>x.GetProperty("Code").GetString()==SuccessorCode);
                successor=target.GetProperty("Id").GetGuid();
                if(phase=="day2-deliver" && Mixed)
                {
                    Guid vehicle=target.GetProperty("VehicleLocationId").GetGuid();
                    Require(vehicle!=s.Vehicle &&
                        !before.GetProperty("openings").EnumerateArray().Any(x=>x.GetProperty("StockLocationId").GetGuid()==vehicle) &&
                        !before.GetProperty("balances").EnumerateArray().Any(x=>x.GetProperty("StockLocationId").GetGuid()==vehicle),
                        "mixed successor needs a distinct vehicle with no SKU opening or balance");
                }
            }
            var source=phase=="day2-close"?before.GetProperty("deliveries").EnumerateArray()
                .Single(x=>x.GetProperty("TripId").GetGuid()==successor):original;
            var info=new ProcessStartInfo("node"){WorkingDirectory=Path.Combine(root,"web"),UseShellExecute=false,CreateNoWindow=true};
            foreach(var arg in new[]{"node_modules/@playwright/test/cli.js","test","--config","playwright.b01e3-w3d-positive.config.ts"})
                info.ArgumentList.Add(arg);
            bool a=s.Tenant=="tenant-a";
            string prefix=a?"":"PEER_";
            var env=new Dictionary<string,string>{
                ["APP02C1_WEB_URL"]=host.WebUrl,["APP02C1_RUN_ID"]=run.Id,["B01W3D_POSITIVE_DIR"]=path,
                ["B01W3D_MODE"]=mode,["B01W3D_PHASE"]=phase,["B01W3D_TENANT"]=s.Tenant,
                ["B01W3D_TRIP"]=s.Trip.ToString("D"),["B01W3D_NEXT_TRIP"]=successor.ToString("D"),
                ["B01W3D_DELIVERY"]=source.GetProperty("Id").GetGuid().ToString("D"),
                ["B01W3D_SOURCE_LINE"]=source.GetProperty("BusinessSourceLineId").GetGuid().ToString("D"),
                ["B01W3D_A_ORDER"]=s.AOrder.ToString("D"),["B01W3D_A_LINE"]=s.ALine.ToString("D"),
                ["B01W3D_A_CONFIRM"]=s.AConfirm.ToString("D"),["B01W3D_A_RIGHT"]=s.ARight.ToString("D"),
                ["APP03_SOURCE_TOKEN"]=a?host.SourceToken:host.PeerToken,
                ["APP03_RECEIVER_TOKEN"]=a?host.ReceiverToken:host.PeerToken,
                ["APP03_CASHIER_TOKEN"]=a?host.CashierToken:host.FinanceCredentials!["PEER_CASHIER"],
                ["APP03_ACCOUNTANT_TOKEN"]=host.FinanceCredentials![prefix+"ACCOUNTANT"],
                ["APP03_RECONCILER_TOKEN"]=host.FinanceCredentials[prefix+"RECONCILER"],
                ["APP03_OWNER_TOKEN"]=host.FinanceCredentials[prefix+"OWNER"],
                ["APP03_OPS_TOKEN"]=host.CloseCredentials![prefix+"OPS"],
                ["APP03_PEER_OPS_TOKEN"]=host.CloseCredentials[a?"PEER_OPS":"OPS"],
                ["APP03_PEER_SOURCE_TOKEN"]=a?host.PeerToken:host.SourceToken,
                ["APP03_PEER_RECEIVER_TOKEN"]=a?host.PeerToken:host.ReceiverToken
            };
            foreach(var item in env)info.Environment[item.Key]=item.Value;
            using var process=Process.Start(info)??throw new InvalidOperationException("W3D positive Chromium unavailable.");
            try
            {
                if(phase=="day2-deliver" && Mixed)
                    transferProof=await CoordinateTransfer(host,s,successor,path,process,ct);
                await process.WaitForExitAsync(ct);
            }
            finally{if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}}
            // Preserve incomplete browser receipt before the SQL snapshot and owned cleanup.
            string receiptPath=Path.Combine(path,"browser.json");
            if(File.Exists(receiptPath))
                browser=JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(receiptPath,CancellationToken.None),Json);
            Require(process.ExitCode==0,phase+"/"+s.Tenant+" Chromium failed");
            Require(browser.ValueKind==JsonValueKind.Object,"missing browser receipt");
            Require(browser.GetProperty("status").GetString()=="PASS"&&browser.GetProperty("runId").GetString()==run.Id
                &&browser.GetProperty("phase").GetString()==phase&&browser.GetProperty("tenant").GetString()==s.Tenant
                &&browser.GetProperty("mode").GetString()==mode&&browser.GetProperty("trip").GetGuid()==s.Trip,"browser identity");
            replayProof=await VerifyBoundaryReplay(host,s,phase,browser,ct);
            await VerifyDownstreamRoles(host,s,phase,browser,liveRevocations,ct);
            pass=true;
        }
        finally
        {
            // Retain read-only SQL even on browser failure, before owned cleanup.
            var after=await Snapshot(s,CancellationToken.None);
            var peerAfter=await Snapshot(peer,CancellationToken.None);
            phases.Add(new{phase,subject=s,before,after,peerBefore,peerAfter,
                browser=browser.ValueKind==JsonValueKind.Undefined?(JsonElement?)null:browser,replayProof,transferProof,liveRevocations,pass});
            Require(JsonElement.DeepEquals(peerBefore,peerAfter),"peer changed during "+phase+"/"+s.Tenant);
        }
    }

    // Re-observe the same original browser command at the completed phase
    // boundary; the two SQL images bracket this independent replay only.
    private static readonly string[] ReplayTables=[
        "BusinessCommand","BusinessSource","BusinessSourceLine","LedgerEffect","Trip",
        "D3TripUnload","D3TripUnloadLine","D3BQuotaRelease","App05TripClosure",
        "App05TripCloseRejection","PhysicalStockBalance","StockRight","App03LotUnload"];
    private Task<DevF01Evidence.TableState[]> ReplayState()=>ProtectedState(ReplayTables);

    // D4 lives outside dbo. Capture all relevant accounting tables, including
    // journal/report headers, so a denied/replayed command cannot hide effects.
    private async Task<DevF01Evidence.TableState[]> ProtectedState(string[] tables)
    {
        foreach(var tenant in DemoRun.Tenants) await run.Verify(tenant,app03Session:true);
        var result=(await DevF01Evidence.Capture(run,tables)).ToList();
        foreach(var tenant in DemoRun.Tenants)
        {
            await using var db=new SqlConnection(run.Connection(tenant));
            foreach(var (schema,table) in new (string,string)[] {
                ("d4accounting","Receipt"),("d4accounting","Posting"),("d4accounting","Journal"),
                ("d4app","AccountingReport"),("d4app","AccountingReportLine"),("d4app","AccountingCase"),
                ("d4app","AccountingCorrection") })
            {
                var rows=(await db.QueryAsync<string>($"""
                    SELECT (SELECT source.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)
                    FROM [{schema}].[{table}] source
                    """)).Order(StringComparer.Ordinal).ToArray();
                result.Add(new(tenant,schema+"."+table,rows.LongLength,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows))))));
            }
        }
        return result.ToArray();
    }

    private async Task<object?> VerifyBoundaryReplay(App03DevHost host,Subject s,string phase,
        JsonElement browser,CancellationToken ct)
    {
        if(phase=="nextday-read")return null;
        bool close=phase.EndsWith("-close",StringComparison.Ordinal);
        string suffix=close?"/close":"/unload";
        var call=browser.GetProperty("calls").EnumerateArray()
            .Single(x=>x.GetProperty("path").GetString()!.EndsWith(suffix,StringComparison.Ordinal));
        string path=call.GetProperty("path").GetString()!;
        var input=call.GetProperty("request");
        var prior=call.GetProperty("response");
        bool a=s.Tenant=="tenant-a";
        string token=close?host.CloseCredentials![a?"OPS":"PEER_OPS"]:a?host.ReceiverToken:host.PeerToken;
        var before=await ReplayState();
        using var request=new HttpRequestMessage(HttpMethod.Post,host.WebUrl+path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        request.Content=JsonContent.Create(input,options:Json);
        using var response=await host.Client.SendAsync(request,ct);
        var result=await response.Content.ReadFromJsonAsync<JsonElement>(Json,ct);
        var after=await ReplayState();
        Require(response.IsSuccessStatusCode && (int)response.StatusCode==200 &&
            before.SequenceEqual(after),"independent replay changed protected rows");
        if(close)Require(JsonElement.DeepEquals(prior,result),"close original receipt");
        else Require(prior.GetProperty("sourceId").GetGuid()==result.GetProperty("sourceId").GetGuid()
            && result.GetProperty("replayed").GetBoolean(),"unload original receipt");
        return new {s.Tenant,phase,role=close?"OPS":"RECEIVER",path,request=input,
            httpStatus=(int)response.StatusCode,response=result,before,after};
    }

    // Reuse the existing APP-05 scratch fault/assignment pattern. Every
    // mutation is scoped to the verified owned DB, and restored in finally.
    private const string OwnedSql = """
        IF DB_NAME()<>@Name OR NOT EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId=@Nonce)
            OR NOT EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce=@Nonce)
            OR NOT EXISTS(SELECT 1 FROM dbo.LocalApp03Session WHERE RunId=@Nonce AND TenantId=@Tenant)
            THROW 51925,'W3D evidence scope mismatch.',1;
        """;
    private static readonly string[] TransferTables=[.. ReplayTables,
        "App05ASuccessorCommand","App05ASuccessor","App05AHeldTransfer","App05AHeldTransferLot",
        "App05AHeldExecution","AReservation","F03Lot","F03LotHold","F03LotLoad","F03LotIssue",
        "TripManifest","TripManifestLine","StockPool","PhysicalStockMovement","CashReceipt",
        "CashHandoverOffer","CashHandoverAcceptance","ReceivableOpenItem","SaleDelivery"];
    private Task<DevF01Evidence.TableState[]> TransferState()=>ProtectedState(TransferTables);

    private static async Task<JsonElement> AwaitCheckpoint(string folder,string name,Process child,CancellationToken ct)
    {
        string file=Path.Combine(folder,name+".json");
        while(!File.Exists(file) && !child.HasExited) await Task.Delay(50,ct);
        Require(File.Exists(file),"missing "+name);
        return JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(file,ct),Json);
    }

    private static async Task<(int Status,JsonElement Body)> Post(App03DevHost host,string token,string path,
        JsonElement body,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,host.WebUrl+path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        request.Content=JsonContent.Create(body,options:Json);
        using var response=await host.Client.SendAsync(request,ct);
        string raw=await response.Content.ReadAsStringAsync(ct);
        JsonElement value=JsonSerializer.SerializeToElement<object?>(null,Json);
        if(!string.IsNullOrWhiteSpace(raw))
        {
            try{value=JsonSerializer.Deserialize<JsonElement>(raw,Json);}
            catch(JsonException){ /* Status only for framework error pages; do not retain raw HTML. */ }
        }
        return ((int)response.StatusCode,value);
    }

    private async Task<object> CoordinateTransfer(App03DevHost host,Subject s,Guid successor,string folder,
        Process child,CancellationToken ct)
    {
        var intent=await AwaitCheckpoint(folder,"transfer-intent",child,ct);
        string path="/api/synthetic/app05/trip-close/trips/"+s.Trip.ToString("D")+"/a-remainders/"+s.ALine.ToString("D")+"/transfer-held";
        var input=intent.GetProperty("request");
        Guid command=input.GetProperty("commandId").GetGuid();
        Require(intent.GetProperty("path").GetString()==path && command!=Guid.Empty &&
            input.GetProperty("destinationTripId").GetGuid()==successor &&
            input.GetProperty("confirmSourceId").GetGuid()==s.AConfirm &&
            input.GetProperty("originalRightId").GetGuid()==s.ARight,"exact owned transfer intent");
        const string actor="app05-tenant-ops";
        string token=host.CloseCredentials![s.Tenant=="tenant-a"?"OPS":"PEER_OPS"];
        var scope=new {s.Tenant,Name=run.Name(s.Tenant),Nonce=run.Id,Actor=actor,Trip=successor};
        await run.Verify(s.Tenant,app03Session:true);
        await using var db=new SqlConnection(run.Connection(s.Tenant));
        var before=await TransferState();
        var sqlBefore=await Snapshot(s,ct);
        // Sequence consumption survives transaction rollback. Use a fresh,
        // command-specific scratch sequence referenced only by the exact trigger
        // branch immediately before THROW. This observes actual trigger firing
        // rather than treating any HTTP 500 as the expected SQL fault.
        Require(DemoRun.Tenants.Contains(s.Tenant),"owned tenant");
        string sequence="dbo.W3DTransferFault_"+command.ToString("N");
        string trigger="dbo.TR_W3DTransferFault_"+command.ToString("N");
        string createSequence=$"CREATE SEQUENCE {sequence} AS int START WITH 1 INCREMENT BY 1 MINVALUE 1 MAXVALUE 2147483647 NO CYCLE NO CACHE;";
        string statement=$"""
            CREATE TRIGGER {trigger} ON dbo.App05ASuccessorCommand AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS(SELECT 1 FROM inserted WHERE TenantId=N'{s.Tenant}' AND ActorId=N'{actor}' AND CommandId='{command:D}')
                BEGIN
                    DECLARE @fired int;
                    SET @fired=NEXT VALUE FOR {sequence};
                    THROW 51926,'W3D synthetic successor precommit fault.',1;
                END;
            END;
            """;
        var faultScope=new {scope.Tenant,scope.Name,scope.Nonce,Sequence=sequence,Trigger=trigger};
        await db.OpenAsync(ct);
        await using(var install=(SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            await db.ExecuteAsync(new CommandDefinition(OwnedSql+" EXEC(@CreateSequence); EXEC(@Statement);",
                new {scope.Tenant,scope.Name,scope.Nonce,CreateSequence=createSequence,Statement=statement},
                transaction:install,cancellationToken:ct));
            await install.CommitAsync(ct);
        }
        Task<int?> ReadFiring(CancellationToken token) => db.QuerySingleAsync<int?>(new CommandDefinition(
            OwnedSql+" SELECT CONVERT(int,last_used_value) FROM sys.sequences WHERE object_id=OBJECT_ID(@Sequence,N'SO');",
            faultScope,cancellationToken:token));
        int faultStatus=0,triggerPresent=0;
        int? beforeValue=null,afterValue=null;
        bool removed=false;
        try
        {
            triggerPresent=await db.QuerySingleAsync<int>(new CommandDefinition(OwnedSql+"""
                SELECT COUNT(*) FROM sys.triggers WHERE object_id=OBJECT_ID(@Trigger,N'TR')
                    AND parent_id=OBJECT_ID(N'dbo.App05ASuccessorCommand') AND is_disabled=0;
                """,faultScope,cancellationToken:ct));
            beforeValue=await ReadFiring(ct);
            Require(triggerPresent==1 && beforeValue is null,"exact unused fault trigger witness");
            faultStatus=(await Post(host,token,path,input,ct)).Status;
            afterValue=await ReadFiring(ct);
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await db.ExecuteAsync(new CommandDefinition(OwnedSql+$" DROP TRIGGER {trigger}; DROP SEQUENCE {sequence};",
                faultScope,cancellationToken:cleanup.Token));
            removed=await db.QuerySingleAsync<int>(new CommandDefinition(OwnedSql+"""
                SELECT CASE WHEN OBJECT_ID(@Trigger,N'TR') IS NULL AND OBJECT_ID(@Sequence,N'SO') IS NULL
                    THEN 1 ELSE 0 END;
                """,faultScope,cancellationToken:cleanup.Token))==1;
            // Keep the observation even when the HTTP request or assertion fails.
            await File.WriteAllTextAsync(Path.Combine(folder,"transfer-fault-witness.json"),
                JsonSerializer.Serialize(new {faultStatus,witness=new {kind="OWNED_SQL_SEQUENCE_TRIGGER_V1",
                    runId=run.Id,s.Tenant,actor,commandId=command,sequence,trigger,triggerPresent,beforeValue,afterValue,removed}},Json),
                CancellationToken.None);
        }
        var faultWitness=new {kind="OWNED_SQL_SEQUENCE_TRIGGER_V1",runId=run.Id,s.Tenant,actor,
            commandId=command,sequence,trigger,triggerPresent,beforeValue,afterValue,removed};
        var rolledBack=await TransferState();
        var sqlRollback=await Snapshot(s,ct);
        Require(faultStatus==500 && triggerPresent==1 && beforeValue is null && afterValue==1 && removed &&
            before.SequenceEqual(rolledBack) &&
            JsonElement.DeepEquals(sqlBefore,sqlRollback),"transfer fault rolls back all protected effects");

        // Hold only the original command identity gate; both browser dispatches
        // must be observed as distinct SQL waiters before release.
        string gate="APP02:EVENT:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            s.Tenant+"\0APP05:"+actor+"\0"+command.ToString("N"))));
        await using var holderDb=new SqlConnection(run.Connection(s.Tenant));
        await holderDb.OpenAsync(ct);
        await using var holder=(SqlTransaction)await holderDb.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
        int owner=await holderDb.ExecuteScalarAsync<int>(new CommandDefinition("SELECT @@SPID",transaction:holder,cancellationToken:ct));
        int acquired=await holderDb.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource=@Key,@LockMode='Exclusive',
                @LockOwner='Transaction',@LockTimeout=0;
            SELECT @result;
            """,new{Key=gate},holder,cancellationToken:ct));
        Require(acquired>=0,"transfer race gate acquired");
        int[] waiters=[];
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder,"transfer-ready"),"READY",ct);
            var watch=Stopwatch.StartNew();
            while(watch.Elapsed<TimeSpan.FromSeconds(3))
            {
                waiters=(await db.QueryAsync<int>(new CommandDefinition("""
                    SELECT DISTINCT CONVERT(int,w.request_session_id)
                    FROM sys.dm_tran_locks w JOIN sys.dm_tran_locks g
                      ON g.resource_type=w.resource_type AND g.resource_database_id=w.resource_database_id
                      AND g.resource_associated_entity_id=w.resource_associated_entity_id
                      AND g.resource_description=w.resource_description
                    WHERE g.request_session_id=@Owner AND w.request_session_id<>@Owner
                      AND w.resource_type=N'APPLICATION' AND w.resource_database_id=DB_ID()
                      AND w.request_owner_type=N'TRANSACTION' AND w.request_mode=N'X'
                      AND w.request_status=N'WAIT' AND g.request_owner_type=N'TRANSACTION'
                      AND g.request_mode=N'X' AND g.request_status=N'GRANT'
                    """,new{Owner=owner},commandTimeout:2,cancellationToken:ct))).Order().ToArray();
                if(waiters.Length==2)break;
                await Task.Delay(50,ct);
            }
            Require(waiters.Length==2,"two distinct directed transfer waiters");
        }
        finally{await holder.RollbackAsync(CancellationToken.None);}
        var race=await AwaitCheckpoint(folder,"transfer-committed",child,ct);
        Require(race.GetProperty("path").GetString()==path &&
            JsonElement.DeepEquals(race.GetProperty("request"),input),"race original envelope");
        var committed=await TransferState();
        var sqlCommitted=await Snapshot(s,ct);
        Require(before.Where(x=>x.Tenant!=s.Tenant).SequenceEqual(committed.Where(x=>x.Tenant!=s.Tenant)),
            "transfer race peer unchanged");
        int revoked=0,restored=0,denied=0;
        try
        {
            revoked=await db.ExecuteAsync(new CommandDefinition(OwnedSql+"""
                UPDATE dbo.App05TripOperator SET IsActive=0
                WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Actor AND IsActive=1;
                """,scope,cancellationToken:ct));
            Require(revoked==1,"revoke exact successor assignment");
            denied=(await Post(host,token,path,input,ct)).Status;
        }
        finally
        {
            if(revoked==1)
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                restored=await db.ExecuteAsync(new CommandDefinition(OwnedSql+"""
                    UPDATE dbo.App05TripOperator SET IsActive=1
                    WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Actor AND IsActive=0;
                    """,scope,cancellationToken:cleanup.Token));
            }
        }
        var afterRevoked=await TransferState();
        var sqlAfterRevoked=await Snapshot(s,ct);
        Require(denied==403 && restored==1 && committed.SequenceEqual(afterRevoked) &&
            JsonElement.DeepEquals(sqlCommitted,sqlAfterRevoked),"revoked original transfer has no effects");
        await File.WriteAllTextAsync(Path.Combine(folder,"transfer-restored"),"READY",ct);
        return new {s.Tenant,origin=s.Trip,destination=successor,actor,path,request=input,faultStatus,
            expectedFaultSqlNumber=51926,faultWitness,before,rolledBack,sqlBefore,sqlRollback,gate,holderSpid=owner,waiters,
            race,committed,sqlCommitted,revoked,restored,denied,afterRevoked,sqlAfterRevoked};
    }

    private async Task VerifyDownstreamRoles(App03DevHost host,Subject s,string phase,JsonElement browser,
        List<object> proofs,CancellationToken ct)
    {
        bool a=s.Tenant=="tenant-a";
        string prefix=a?"":"PEER_";
        // Use the exact original browser envelope while the current persisted
        // grant is inactive. No business mutation or substitute identity.
        if(phase=="day1-settle")
        {
            await Probe("/accept","app03-cashier","cashier",a?host.CashierToken:host.FinanceCredentials!["PEER_CASHIER"],false);
            await Probe("/post","app03-d4-accountant","accountant",host.FinanceCredentials![prefix+"ACCOUNTANT"],true);
        }
        else if(phase=="day2-deliver")
        {
            await Probe("/load",a?"f05-receiver":"c1-dev-sales","warehouse",a?host.ReceiverToken:host.PeerToken,false);
            await Probe("/deliver","c1-dev-sales","sales",a?host.SourceToken:host.PeerToken,false);
            await Probe("/post","app03-d4-accountant","accountant",host.FinanceCredentials![prefix+"ACCOUNTANT"],true);
        }
        else if(phase.EndsWith("-close",StringComparison.Ordinal))
            await Probe("/reconcile","app03-d4-reconciler","reconciler",host.FinanceCredentials![prefix+"RECONCILER"],true);

        async Task Probe(string suffix,string actor,string role,string token,bool finance)
        {
            var original=browser.GetProperty("calls").EnumerateArray()
                .Single(x=>x.GetProperty("path").GetString()!.EndsWith(suffix,StringComparison.Ordinal));
            string path=original.GetProperty("path").GetString()!;
            var input=original.GetProperty("request");
            var before=await TransferState();
            var sqlBefore=await Snapshot(s,ct);
            await run.Verify(s.Tenant,app03Session:true);
            await using var db=new SqlConnection(run.Connection(s.Tenant));
            var scope=new{s.Tenant,Name=run.Name(s.Tenant),Nonce=run.Id,Actor=actor,Role=role};
            string update=finance?"""
                UPDATE d4app.ActorRole SET IsActive=@Active WHERE ActorId=@Actor AND RoleCode=@Role AND IsActive=@Old;
                """:"""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=@Active WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode=@Role AND IsActive=@Old;
                """;
            int revoked=0,restored=0,denied=0;
            try
            {
                revoked=await Set(false,true,ct);
                Require(revoked==1,"revoke exact downstream role "+role);
                denied=(await Post(host,token,path,input,ct)).Status;
            }
            finally
            {
                if(revoked==1)
                {
                    using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    restored=await Set(true,false,cleanup.Token);
                }
            }
            var after=await TransferState();
            var sqlAfter=await Snapshot(s,ct);
            Require(denied==403 && restored==1 && before.SequenceEqual(after) &&
                JsonElement.DeepEquals(sqlBefore,sqlAfter),"revoked downstream command no effect "+role);
            proofs.Add(new{s.Tenant,phase,actor,role,path,request=input,revoked,restored,denied,before,after,sqlBefore,sqlAfter});

            Task<int> Set(bool active,bool old,CancellationToken tokenCt)=>db.ExecuteAsync(new CommandDefinition(
                OwnedSql+update,new{scope.Tenant,scope.Name,scope.Nonce,scope.Actor,scope.Role,Active=active,Old=old},
                cancellationToken:tokenCt));
        }
    }

    private async Task<JsonElement> Snapshot(Subject s,CancellationToken ct)
    {
        await run.Verify(s.Tenant,app03Session:true);
        await using var db=new SqlConnection(run.Connection(s.Tenant));
        var args=new{s.Tenant,s.Trip,s.Warehouse,s.Sku,s.ALine,s.Right,s.ARight,SuccessorCode};
        var queries=new Dictionary<string,string>{
            ["trips"]="""
                SELECT Id,Code,Status,VehicleLocationId,BusinessDate FROM dbo.Trip
                WHERE TenantId=@Tenant AND (Id=@Trip OR Code=@SuccessorCode) ORDER BY Id
                """,
            ["balances"]="SELECT StockLocationId,OnHandBaseQuantity,OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY StockLocationId",
            ["openings"]="SELECT * FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY StockLocationId",
            ["pool"]="SELECT * FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku",
            ["rights"]="SELECT * FROM dbo.StockRight WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY Id",
            ["loads"]="""
                SELECT m.Id,m.TripId,m.StockRightId,m.RightKind,m.LoadBusinessSourceId,m.LoadedBaseQuantity,m.LoadedCostAmount,
                    l.LotId,k.Code,l.Quantity FROM dbo.TripManifestLine m
                JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id
                JOIN dbo.F03Lot k ON k.TenantId=l.TenantId AND k.Id=l.LotId
                WHERE m.TenantId=@Tenant AND m.SkuId=@Sku ORDER BY m.Id,l.LotId
                """,
            ["deliveries"]="SELECT * FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY Id",
            ["ar"]="""
                SELECT a.* FROM dbo.ReceivableOpenItem a JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId
                WHERE d.TenantId=@Tenant AND d.SkuId=@Sku ORDER BY a.Id
                """,
            ["cash"]="SELECT * FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip ORDER BY Id",
            ["offer"]="SELECT * FROM dbo.CashHandoverOffer WHERE TenantId=@Tenant AND TripId=@Trip ORDER BY Id",
            ["acceptance"]="SELECT * FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@Trip ORDER BY Id",
            ["release"]="SELECT * FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND StockRightId=@Right",
            ["returns"]="""
                SELECT r.* FROM dbo.D3TripUnloadLine r JOIN dbo.StockRight s ON s.TenantId=r.TenantId AND s.Id=r.StockRightId
                WHERE r.TenantId=@Tenant AND s.SkuId=@Sku ORDER BY r.TripManifestLineId
                """,
            ["lotReturns"]="""
                SELECT r.StockRightId,r.TripUnloadId,u.ManifestLineId,u.LotId,l.Code,u.Quantity
                FROM dbo.App03LotUnload u JOIN dbo.D3TripUnloadLine r ON r.TenantId=u.TenantId AND r.TripManifestLineId=u.ManifestLineId
                JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId
                WHERE u.TenantId=@Tenant AND l.SkuId=@Sku ORDER BY u.ManifestLineId,u.LotId
                """,
            ["lotIssues"]="""
                SELECT i.DeliveryId,i.LotId,l.Code,i.Quantity FROM dbo.F03LotIssue i JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                WHERE i.TenantId=@Tenant AND l.SkuId=@Sku ORDER BY i.DeliveryId,i.LotId
                """,
            ["confirm"]="SELECT * FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@Tenant AND AOrderLineId=@ALine",
            ["assignments"]="SELECT * FROM dbo.App05FollowUpAssignment WHERE TenantId=@Tenant AND TripId=@Trip ORDER BY FollowUpId",
            ["successorCommands"]="SELECT * FROM dbo.App05ASuccessorCommand WHERE TenantId=@Tenant ORDER BY CommandId",
            ["binding"]="SELECT * FROM dbo.App05ASuccessor WHERE TenantId=@Tenant AND OrderLineId=@ALine ORDER BY BindingId",
            ["transfer"]="SELECT * FROM dbo.App05AHeldTransfer WHERE TenantId=@Tenant AND OriginalRightId=@ARight ORDER BY SuccessorRightId",
            ["execution"]="SELECT * FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND OriginalRightId=@ARight ORDER BY RightId",
            ["transferLots"]="SELECT * FROM dbo.App05AHeldTransferLot WHERE TenantId=@Tenant AND OriginalRightId=@ARight ORDER BY SuccessorRightId,LotId",
            ["closure"]="""
                SELECT c.* FROM dbo.App05TripClosure c JOIN dbo.Trip t ON t.TenantId=c.TenantId AND t.Id=c.TripId
                WHERE c.TenantId=@Tenant AND (c.TripId=@Trip OR t.Code=@SuccessorCode) ORDER BY c.TripId
                """,
            ["d4Source"]="""
                SELECT c.* FROM d4app.CommittedSource c JOIN dbo.SaleDelivery d ON d.Id=c.DeliveryId AND d.BusinessSourceLineId=c.SourceLineId
                WHERE d.TenantId=@Tenant AND d.SkuId=@Sku ORDER BY c.DeliveryId
                """,
            ["d4Receipt"]="""
                SELECT r.* FROM d4accounting.Receipt r JOIN dbo.SaleDelivery d ON d.Id=r.DeliveryId AND d.BusinessSourceLineId=r.SourceLineId
                WHERE d.TenantId=@Tenant AND d.SkuId=@Sku ORDER BY r.Id
                """,
            ["d4Posting"]="""
                SELECT p.* FROM d4accounting.Posting p JOIN dbo.SaleDelivery d ON d.BusinessSourceLineId=p.SourceLineId
                WHERE d.TenantId=@Tenant AND d.SkuId=@Sku ORDER BY p.Id
                """,
            ["d4Report"]="""
                SELECT l.* FROM d4app.AccountingReportLine l JOIN dbo.SaleDelivery d ON d.Id=l.DeliveryId AND d.BusinessSourceLineId=l.SourceLineId
                WHERE d.TenantId=@Tenant AND d.SkuId=@Sku ORDER BY l.ReportId,l.SourceLineId
                """,
            ["ledger"]="""
                SELECT e.* FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                JOIN dbo.BusinessSource b ON b.TenantId=l.TenantId AND b.Id=l.BusinessSourceId
                JOIN dbo.Trip t ON t.TenantId=b.TenantId AND t.Id=b.TripId
                WHERE b.TenantId=@Tenant AND (b.TripId=@Trip OR t.Code=@SuccessorCode) ORDER BY e.Id
                """
        };
        var raw=new Dictionary<string,JsonElement>();
        foreach(var item in queries)
        {
            string value=await db.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT ISNULL(("+item.Value+" FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')",args,cancellationToken:ct));
            using var document=JsonDocument.Parse(value);
            raw.Add(item.Key,document.RootElement.Clone());
        }
        return JsonSerializer.SerializeToElement(raw,Json);
    }

    internal Task WriteReport(string source,bool complete,bool removed,string? failure,object processes,object stops,object databases)=>
        File.WriteAllTextAsync(Path.Combine(folder,"positive-review.json"),JsonSerializer.Serialize(new{
            schema="B01E3_W3D_POSITIVE_V1",source,sourceHeadSha=Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA")??source,
            workflowRunId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),runId=run.Id,mode,
            status=finished&&complete&&removed?"COMPLETE":"INCOMPLETE_OR_FAILED",removed,failure,subjects,phases,clocks,processes,stops,databases
        },Json));
    private static void Require(bool valid,string label)
    {
        if(!valid)throw new InvalidOperationException("W3D positive: "+label);
    }
}
