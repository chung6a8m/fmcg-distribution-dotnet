using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// The original W3B verification is unchanged. This additional invocation owns
// its own scratch and uses the ordinary W3B sale as the custody prerequisite.
internal sealed class B01E3W3CProductEvidence(string root, DemoRun run, string folder)
{
    internal const string Maker = "w3c-product-maker";
    internal const string Checker = "w3c-product-checker";
    private const string Api = "/api/synthetic/app02d3";
    internal sealed record Subject(string Tenant,string Actor,Guid Trip);
    private sealed record Reply(int Status,JsonElement Body);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented=true };
    // All W3B stock, sale, quota, and AR tables plus the unchanged original offer.
    private static readonly string[] UnchangedTables = ["StockPool","StockRight","BQuota",
        "PhysicalStockOpening","PhysicalStockBalance","PhysicalStockMovement","TripManifest","TripManifestLine",
        "F03Lot","F03LotHold","F03LotLoad","F03LotIssue","SaleDelivery","DeliveryStockIssue",
        "ReceivableOpenItem","CashReceipt","ReceiptAllocation","D2ShipToBinding","VerifiedCashEvidence","CashHandoverOffer"];
    private static readonly string[] Tables = [.. UnchangedTables,"BusinessSource","BusinessSourceLine","BusinessCommand",
        "LedgerEffect","CashHandoverAcceptance","CashierCountEvidence","B01E3CashDiscrepancy",
        "B01E3CashDiscrepancyAction","B01E3CashDiscrepancyRecount"];
    private readonly List<object> offers=[];
    private readonly List<object> cashierReads=[];
    private readonly List<object> sql=[];
    private readonly List<object> peers=[];
    private readonly List<object> denials=[];
    private readonly List<JsonElement> browsers=[];
    private bool finished;

    internal async Task<App03DevHost> Execute(App03DevHost host, Subject[] subjects,
        Func<App03DevHost,Task<App03DevHost>> restart,CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var profiles = Path.Combine(Path.GetTempPath(),"fmcg-w3c-"+run.Id);
        if(Directory.Exists(profiles)) throw new InvalidOperationException("W3C browser profile already exists.");
        Directory.CreateDirectory(profiles);
        try
        {
            foreach(var subject in subjects)
            {
                await run.Verify(subject.Tenant,app03Session:true);
                // Fixture-only current-role + exact trip assignment; no cash or CASE
                // writes here. Those must come from real UI/API business commands.
                await using(var db=new SqlConnection(run.Connection(subject.Tenant)))
                {
                    await db.OpenAsync(ct);
                    await using var tx=(SqlTransaction)await db.BeginTransactionAsync(ct);
                    await db.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                        VALUES(@Tenant,@Maker,'cashier_supervisor',1,'W3C-product-fixture'),
                              (@Tenant,@Checker,'case_checker',1,'W3C-product-fixture');
                        INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                        VALUES(@Tenant,@Trip,@Maker,1),(@Tenant,@Trip,@Checker,1);
                        """,new {subject.Tenant,subject.Trip,Maker,Checker},tx,cancellationToken:ct));
                    await tx.CommitAsync(ct);
                }
                var peerBefore=await Peer(subject);
                var command=new {producerId=subject.Actor,commandId=Guid.NewGuid().ToString("D"),
                    sourceNumber="W3C-OFFER-"+Guid.NewGuid().ToString("N"),tripId=subject.Trip,offeredAmount=40000m};
                var offer=await Send(host,subject.Tenant=="tenant-a"?host.SourceToken:host.PeerToken,Api+"/offer",ct,command);
                Require(offer.Status==200 && offer.Body.GetProperty("status").GetString()=="APPLIED","W3C offer failed.");
                Guid id=offer.Body.GetProperty("sourceId").GetGuid();
                offers.Add(new {subject.Tenant,subject.Trip,request=command,response=offer.Body});
                sql.Add(await Snapshot(subject,"before",ct));
                await VerifyCashierReadiness(host,subject,id,ct);
                await Browser(host,subject,"record",id,profiles,ct);
                sql.Add(await Snapshot(subject,"recorded",ct));
                var peerAfter=await Peer(subject);
                Require(peerBefore.SequenceEqual(peerAfter),"W3C record mutated peer.");
                peers.Add(new {subject.Tenant,phase="record",before=peerBefore,after=peerAfter});
            }
            var old=subjects.SelectMany(s=>Credentials(host,s.Tenant).Select(x=>(s.Tenant,Role:x.Key,Token:x.Value))).ToArray();
            host=await restart(host);
            foreach(var credential in old)
            {
                var response=await Send(host,credential.Token,"/api/synthetic/app03/session",ct);
                denials.Add(new {credential.Tenant,credential.Role,status=response.Status});
                Require(response.Status==401,"W3C old host credential accepted.");
            }
            foreach(var subject in subjects)
            {
                var peerBefore=await Peer(subject);
                sql.Add(await Snapshot(subject,"resumed",ct));
                Guid offer=await OfferId(subject,ct);
                await Browser(host,subject,"resolve",offer,profiles,ct);
                sql.Add(await Snapshot(subject,"resolved",ct));
                var peerAfter=await Peer(subject);
                Require(peerBefore.SequenceEqual(peerAfter),"W3C resolve mutated peer.");
                peers.Add(new {subject.Tenant,phase="resolve",before=peerBefore,after=peerAfter});
            }
            finished=true;
            return host;
        }
        finally
        {
            // Persistent Chromium profile contains local storage and session data.
            // It is never uploaded; remove only the directory owned by this run.
            Directory.Delete(profiles,recursive:true);
        }
    }

    internal Task WriteReport(string source,bool completed,bool removed,object processes,object stops,object databases) =>
        File.WriteAllTextAsync(Path.Combine(folder,"w3c-review.json"),JsonSerializer.Serialize(new
        {
            schema="B01E3_W3C_PRODUCT_V1",source,sourceHeadSha=Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA")??source,
            workflowRunId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),runId=run.Id,
            status=finished&&completed&&removed?"COMPLETE":"INCOMPLETE_OR_FAILED",
            removed,offers,sql,peers,denials,browsers,cashierReads,processes,stops,databases
        },Json));

    private static Dictionary<string,string> Credentials(App03DevHost host,string tenant)
    {
        bool peer=tenant=="tenant-b";
        string prefix=peer?"PEER_":"";
        return new()
        {
            ["CASHIER"]=peer?host.FinanceCredentials!["PEER_CASHIER"]:host.CashierToken,
            ["ASSIGNEE"]=host.CloseCredentials![prefix+"ASSIGNEE"],
            ["MAKER"]=host.CloseCredentials[prefix+"W3C_MAKER"],
            ["CHECKER"]=host.CloseCredentials[prefix+"W3C_CHECKER"]
        };
    }

    private async Task<DevF01Evidence.TableState[]> Peer(Subject subject) =>
        (await DevF01Evidence.Capture(run,Tables)).Where(x=>x.Tenant!=subject.Tenant).ToArray();

    private async Task<Guid> OfferId(Subject subject,CancellationToken ct)
    {
        await run.Verify(subject.Tenant,app03Session:true);
        await using var db=new SqlConnection(run.Connection(subject.Tenant));
        return await db.QuerySingleAsync<Guid>(new CommandDefinition("""
            SELECT Id FROM dbo.CashHandoverOffer WHERE TenantId=@Tenant AND TripId=@Trip
            """,new {subject.Tenant,subject.Trip},cancellationToken:ct));
    }

    private static async Task<Reply> Send(App03DevHost host,string token,string path,CancellationToken ct,object? input=null)
    {
        using var request=new HttpRequestMessage(input is null?HttpMethod.Get:HttpMethod.Post,host.WebUrl+path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        if(input is not null)request.Content=JsonContent.Create(input,options:Json);
        using var response=await host.Client.SendAsync(request,ct);
        JsonElement body=default;
        if(response.IsSuccessStatusCode)body=await response.Content.ReadFromJsonAsync<JsonElement>(Json,ct);
        return new((int)response.StatusCode,body);
    }

    // Read-only real signed cashier preflight, before Chromium. Record each
    // response (only the three scoped D3 reads; never credentials/headers).
    // A missing assignment, bad response, or wrong offer fails rather than
    // provisioning additional authority or choosing a different trip.
    private async Task VerifyCashierReadiness(App03DevHost host,Subject subject,Guid offer,CancellationToken ct)
    {
        string token=Credentials(host,subject.Tenant)["CASHIER"];
        async Task<JsonElement> Read(string kind,string path)
        {
            Reply response;
            try { response=await Send(host,token,path,ct); }
            catch(Exception ex)
            {
                cashierReads.Add(new {subject.Tenant,subject.Trip,offer,kind,status=(int?)null,
                    body=(JsonElement?)null,failureType=ex.GetType().Name});
                throw;
            }
            cashierReads.Add(new {subject.Tenant,subject.Trip,offer,kind,status=response.Status,
                body=response.Body.ValueKind==JsonValueKind.Undefined?(JsonElement?)null:response.Body,
                failureType=(string?)null});
            Require(response.Status==200,$"W3C cashier {subject.Tenant}/{kind} returned {response.Status}.");
            return response.Body;
        }
        var identity=await Read("identity",Api+"/session");
        Require(identity.GetProperty("tenantId").GetString()==subject.Tenant
            && identity.GetProperty("actorId").GetString()=="app03-cashier"
            && identity.GetProperty("sessionId").GetString()==run.Id
            && identity.GetProperty("roles").EnumerateArray().Any(x=>x.GetString()=="cashier"),
            "W3C signed cashier identity mismatch.");
        var queue=await Read("queue",Api+"/trips");
        var matches=queue.EnumerateArray().Where(x=>x.GetProperty("tripId").GetGuid()==subject.Trip).ToArray();
        Require(matches.Length==1 && matches[0].GetProperty("pendingOfferId").GetGuid()==offer
            && matches[0].GetProperty("pendingOfferAmount").GetDecimal()==40000m,
            "W3C cashier queue lacks the exact assigned trip/offer.");
        var report=await Read("report",Api+"/trips/"+subject.Trip.ToString("D"));
        Require(report.GetProperty("tripId").GetGuid()==subject.Trip
            && report.GetProperty("pendingOfferId").GetGuid()==offer
            && report.GetProperty("pendingOfferAmount").GetDecimal()==40000m
            && report.GetProperty("canAccept").GetBoolean()
            && report.GetProperty("cashDiscrepancyEnabled").GetBoolean()
            && report.GetProperty("cashDiscrepancyAssignees").EnumerateArray().Any(x=>x.GetString()=="app05-assignee"),
            "W3C cashier report is not eligible for the expected count.");
    }

    private async Task Browser(App03DevHost host,Subject subject,string phase,Guid offer,string profiles,CancellationToken ct)
    {
        var info=new ProcessStartInfo("node"){WorkingDirectory=Path.Combine(root,"web"),UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in new[]{"node_modules/@playwright/test/cli.js","test","--config","playwright.b01e3-w3c.config.ts"})
            info.ArgumentList.Add(arg);
        info.Environment["APP02C1_WEB_URL"]=host.WebUrl;
        info.Environment["APP02C1_RUN_ID"]=run.Id;
        info.Environment["B01W3C_DIR"]=folder;
        info.Environment["B01W3C_PHASE"]=phase;
        info.Environment["B01W3C_TENANT"]=subject.Tenant;
        info.Environment["B01W3C_TRIP"]=subject.Trip.ToString("D");
        info.Environment["B01W3C_OFFER"]=offer.ToString("D");
        info.Environment["B01W3C_PROFILE"]=Path.Combine(profiles,subject.Tenant);
        foreach(var credential in Credentials(host,subject.Tenant))
            info.Environment["B01W3C_"+credential.Key]=credential.Value;
        using var process=Process.Start(info)??throw new InvalidOperationException("W3C Chromium unavailable.");
        try
        {
            await process.WaitForExitAsync(ct);
            Require(process.ExitCode==0,"W3C browser failed "+phase+"/"+subject.Tenant);
        }
        finally
        {
            if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();}
        }
        var raw=JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(folder,phase+"-"+subject.Tenant+".json"),ct),Json);
        Require(raw.GetProperty("status").GetString()=="PASS" && raw.GetProperty("runId").GetString()==run.Id
            && raw.GetProperty("tenant").GetString()==subject.Tenant && raw.GetProperty("phase").GetString()==phase
            && raw.GetProperty("trip").GetGuid()==subject.Trip && raw.GetProperty("offer").GetGuid()==offer,"W3C receipt scope mismatch.");
        browsers.Add(raw);
    }

    private async Task<object> Snapshot(Subject subject,string phase,CancellationToken ct)
    {
        await run.Verify(subject.Tenant,app03Session:true);
        await using var db=new SqlConnection(run.Connection(subject.Tenant));
        var args=new {subject.Tenant,subject.Trip};
        async Task<JsonElement> Read(string label, JsonValueKind kind, string query)
        {
            // FOR JSON can emit no text for an empty rowset. Make the array
            // projection a scalar SQL expression so empty arrays are explicit.
            // Never replace missing financial objects or malformed JSON.
            string raw = kind == JsonValueKind.Array
                ? await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT COALESCE(NULLIF((" + query + "),N''),N'[]')",args,cancellationToken:ct))
                : string.Concat(await db.QueryAsync<string>(new CommandDefinition(query,args,cancellationToken:ct)));
            JsonElement value;
            try { value = JsonSerializer.Deserialize<JsonElement>(raw); }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"W3C invalid SQL JSON {subject.Tenant}/{phase}/{label}.",ex);
            }
            Require(value.ValueKind == kind,$"W3C invalid SQL shape {subject.Tenant}/{phase}/{label}.");
            return value;
        }
        var financial=await Read("financial",JsonValueKind.Object,"""
            SELECT
              (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l
                ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId JOIN dbo.BusinessSource s
                ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='CUSTODY') AS custody,
              (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l
                ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId JOIN dbo.BusinessSource s
                ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='FUND') AS fund,
              (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) AS ledgerRows,
              (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@Trip) AS acceptance,
              (SELECT COUNT(*) FROM dbo.CashierCountEvidence WHERE TenantId=@Tenant AND TripId=@Trip) AS verifiedCounts,
              (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip) AS receipts,
              (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS arRows,
              (SELECT COALESCE(SUM(OutstandingAmount),0) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS outstanding,
              (SELECT COALESCE(SUM(OnHandBaseQuantity),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) AS stockQty,
              (SELECT COALESCE(SUM(OnHandCostAmount),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) AS stockCost
              FOR JSON PATH,WITHOUT_ARRAY_WRAPPER
            """);
        var cases=await Read("cases",JsonValueKind.Array,"""
            SELECT c.*,s.BusinessCommandId,s.SourceNumber,s.ActorId AS SourceActor,b.CommandId,b.OutcomeCode,
              (SELECT COUNT(*) FROM dbo.BusinessSourceLine l WHERE l.TenantId=c.TenantId AND l.BusinessSourceId=c.CaseId) AS postingLines
            FROM dbo.B01E3CashDiscrepancy c JOIN dbo.BusinessSource s ON s.TenantId=c.TenantId AND s.Id=c.CaseId
              JOIN dbo.BusinessCommand b ON b.TenantId=s.TenantId AND b.Id=s.BusinessCommandId
            WHERE c.TenantId=@Tenant AND c.TripId=@Trip FOR JSON PATH,INCLUDE_NULL_VALUES
            """);
        var actions=await Read("actions",JsonValueKind.Array,"""
            SELECT a.ActionId,a.CaseId,a.ActorId,a.CommandId,a.Kind,a.ParentId,a.Reason,a.EvidenceRef,a.EventNo
            FROM dbo.B01E3CashDiscrepancyAction a JOIN dbo.B01E3CashDiscrepancy c ON c.TenantId=a.TenantId AND c.CaseId=a.CaseId
            WHERE c.TenantId=@Tenant AND c.TripId=@Trip ORDER BY a.EventNo FOR JSON PATH,INCLUDE_NULL_VALUES
            """);
        var recounts=await Read("recounts",JsonValueKind.Array,"""
            SELECT r.*,s.SourceNumber,s.ActorId AS SourceActor,b.CommandId,b.OutcomeCode,a.AcceptedAmount,a.EvidenceRef AS AcceptanceEvidence,
              v.VerificationStatus,v.CountedAmount AS VerifiedAmount,v.CountedBy AS VerifiedBy,
              (SELECT COUNT(*) FROM dbo.BusinessSourceLine l WHERE l.TenantId=r.TenantId AND l.BusinessSourceId=r.SourceId) AS postingLines
            FROM dbo.B01E3CashDiscrepancyRecount r JOIN dbo.BusinessSource s ON s.TenantId=r.TenantId AND s.Id=r.SourceId
              JOIN dbo.BusinessCommand b ON b.TenantId=s.TenantId AND b.Id=s.BusinessCommandId
              LEFT JOIN dbo.CashHandoverAcceptance a ON a.TenantId=r.TenantId AND a.Id=r.SourceId
              LEFT JOIN dbo.CashierCountEvidence v ON v.TenantId=r.TenantId AND v.EvidenceRef=r.VerifiedCountRef
            WHERE r.TenantId=@Tenant AND r.TripId=@Trip FOR JSON PATH,INCLUDE_NULL_VALUES
            """);
        var effects=await Read("effects",JsonValueKind.Array,"""
            SELECT e.LedgerKind,e.AmountDelta,e.QuantityDelta,r.SourceId
            FROM dbo.B01E3CashDiscrepancyRecount r JOIN dbo.BusinessSourceLine l ON l.TenantId=r.TenantId AND l.BusinessSourceId=r.SourceId
              JOIN dbo.LedgerEffect e ON e.TenantId=l.TenantId AND e.BusinessSourceLineId=l.Id
            WHERE r.TenantId=@Tenant AND r.TripId=@Trip ORDER BY e.LedgerKind FOR JSON PATH,INCLUDE_NULL_VALUES
            """);
        var unchanged = (await DevF01Evidence.Capture(run,UnchangedTables))
            .Where(x=>x.Tenant==subject.Tenant).ToArray();
        return new {subject.Tenant,subject.Trip,phase,financial,cases,actions,recounts,effects,unchanged};
    }

    private static void Require(bool value,string message)
    {
        if(!value)throw new InvalidOperationException(message);
    }
}
