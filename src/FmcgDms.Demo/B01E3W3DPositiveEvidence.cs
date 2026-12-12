using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
            try{await process.WaitForExitAsync(ct);}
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
            pass=true;
        }
        finally
        {
            // Retain read-only SQL even on browser failure, before owned cleanup.
            var after=await Snapshot(s,CancellationToken.None);
            var peerAfter=await Snapshot(peer,CancellationToken.None);
            phases.Add(new{phase,subject=s,before,after,peerBefore,peerAfter,
                browser=browser.ValueKind==JsonValueKind.Undefined?(JsonElement?)null:browser,replayProof,pass});
            Require(JsonElement.DeepEquals(peerBefore,peerAfter),"peer changed during "+phase+"/"+s.Tenant);
        }
    }

    // Re-observe the same original browser command at the completed phase
    // boundary; the two SQL images bracket this independent replay only.
    private static readonly string[] ReplayTables=[
        "BusinessCommand","BusinessSource","BusinessSourceLine","LedgerEffect","Trip",
        "D3TripUnload","D3TripUnloadLine","D3BQuotaRelease","App05TripClosure",
        "App05TripCloseRejection","PhysicalStockBalance","StockRight","App03LotUnload"];
    private async Task<DevF01Evidence.TableState[]> ReplayState()
    {
        foreach(var tenant in DemoRun.Tenants) await run.Verify(tenant,app03Session:true);
        return await DevF01Evidence.Capture(run,ReplayTables);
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
