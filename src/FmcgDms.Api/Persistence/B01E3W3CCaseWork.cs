using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record W3CCaseWorkInput(Guid CommandId, Guid TripId, Guid CaseId,
    string Kind, Guid? ParentId, string Reason, string EvidenceRef);
internal sealed record W3CCaseWorkResult(string Status, string Code, Guid CommandId,
    Guid CaseId, Guid? ActionId, bool Replayed);

// The assigned investigator supplies nonfinancial evidence. Existing APP-02
// supervisor/checker roles require an explicit live grant AND trip scope.
// Neither an ops nor a cashier title confers these approvals. No grants seeded.
internal static class B01E3W3CCaseWork
{
    internal const string Report = "REPORT";
    internal const string Propose = "PROPOSE_RECOUNT";
    internal const string Approve = "APPROVE_RECOUNT";
    private const string AssigneeRole = "trip_assignee";
    private const string MakerRole = "cashier_supervisor";
    private const string CheckerRole = "case_checker";
    private static readonly string[] Roles = [AssigneeRole, MakerRole, CheckerRole];

    internal sealed class CaseRow
    {
        public Guid CaseId { get; set; }
        public Guid TripId { get; set; }
        public Guid OfferId { get; set; }
        public string TripCode { get; set; } = "";
        public decimal OfferedAmount { get; set; }
        public decimal CountedAmount { get; set; }
        public string OfferedBy { get; set; } = "";
        public string CountedBy { get; set; } = "";
        public string EvidenceRef { get; set; } = "";
        public string Assignee { get; set; } = "";
        public DateTimeOffset DueAt { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
        public Guid? AcceptanceId { get; set; }
    }

    internal sealed class ActionRow
    {
        public Guid ActionId { get; set; }
        public Guid CommandId { get; set; }
        public string ActorId { get; set; } = "";
        public string Kind { get; set; } = "";
        public Guid? ParentId { get; set; }
        public string Reason { get; set; } = "";
        public string EvidenceRef { get; set; } = "";
        public DateTimeOffset RecordedAt { get; set; }
    }

    private sealed class StoredAction
    {
        public Guid ActionId { get; set; }
        public Guid CaseId { get; set; }
        public string Kind { get; set; } = "";
        public byte[] PayloadHash { get; set; } = [];
    }

    internal sealed class RecountRow
    {
        public Guid ApprovalId { get; set; }
        public Guid SourceId { get; set; }
        public decimal CountedAmount { get; set; }
        public string CountedBy { get; set; } = "";
        public string EvidenceRef { get; set; } = "";
        public DateTimeOffset RecordedAt { get; set; }
    }
    internal sealed record WorkItem(CaseRow Original, ActionRow[] History, RecountRow[] Recounts, string State,
        bool CanReport, bool CanPropose, bool CanApprove);
    internal sealed record RecountApproval(Guid ApprovalId,Guid OfferId,decimal OfferedAmount,string OriginalEvidence);

    internal static async Task<RecountRow[]> Recounts(SqlConnection db,SqlTransaction tx,string tenant,Guid id,CancellationToken ct) =>
        (await db.QueryAsync<RecountRow>(App02a3Sql.Cmd("""
            SELECT ApprovalId,SourceId,CountedAmount,CountedBy,EvidenceRef,RecordedAt
            FROM dbo.B01E3CashDiscrepancyRecount WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND CaseId=@Case ORDER BY RecordedAt,SourceId
            """,new { Tenant=tenant,Case=id },tx,ct))).ToArray();

    // Called within the same D3 trip transaction (or a scoped report transaction).
    // A consumed or superseded approval cannot be used for another physical count.
    internal static async Task<RecountApproval?> ReadRecountApproval(SqlConnection db,SqlTransaction tx,
        string tenant,Guid trip,Guid id,string cashier,CancellationToken ct)
    {
        var row=await db.QuerySingleOrDefaultAsync<CaseRow>(App02a3Sql.Cmd(CaseSql + """
            
            AND c.TripId=@Trip AND c.CaseId=@Case
            """,new { Tenant=tenant,Trip=trip,Case=id },tx,ct));
        if (row is null || row.AcceptanceId.HasValue || row.OfferedAmount<=0
            || row.OfferedAmount!=decimal.Truncate(row.OfferedAmount) || Same(cashier,row.OfferedBy)) return null;
        var history=await History(db,tx,tenant,id,ct);
        if (history.LastOrDefault() is not {Kind:Approve} approved) return null;
        var proposal=history.SingleOrDefault(x=>x.ActionId==approved.ParentId && x.Kind==Propose);
        var report=proposal is null?null:history.SingleOrDefault(x=>x.ActionId==proposal.ParentId && x.Kind==Report);
        if (proposal is null || report is null || !Independent(row,proposal.ActorId)
            || !Independent(row,approved.ActorId) || Same(proposal.ActorId,approved.ActorId)
            || Same(cashier,proposal.ActorId) || Same(cashier,approved.ActorId)
            || !string.Equals(report.ActorId,row.Assignee,StringComparison.Ordinal)
            || !await ActiveScope(db,tx,tenant,trip,row.Assignee,AssigneeRole,ct)
            || !await ActiveScope(db,tx,tenant,trip,proposal.ActorId,MakerRole,ct)
            || !await ActiveScope(db,tx,tenant,trip,approved.ActorId,CheckerRole,ct)
            || (await Recounts(db,tx,tenant,id,ct)).Any(x=>x.ApprovalId==approved.ActionId))
            return null;
        return new(approved.ActionId,row.OfferId,row.OfferedAmount,row.EvidenceRef);
    }

    internal static bool Enabled(TenantConnections connections) =>
        connections.UsesOwnerB01Warehouse && connections.UsesApp05Successor
        && connections.UsesApp03Settlement && connections.UsesApp02d3
        && connections.UsesApp05CloseReadiness;

    private static bool Present(string? text, int max) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= max
        && text == text.Trim() && !text.Any(char.IsControl);

    private static bool Same(string a, string b) => string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    private static bool Independent(CaseRow row, string actor) =>
        !Same(actor,row.OfferedBy) && !Same(actor,row.CountedBy) && !Same(actor,row.Assignee);

    private static string? Role(string? kind) => kind switch
    {
        Report => AssigneeRole, Propose => MakerRole, Approve => CheckerRole, _ => null
    };

    private const string CaseSql = """
        SELECT c.CaseId,c.TripId,c.OfferId,t.Code AS TripCode,c.OfferedAmount,c.CountedAmount,
            o.OfferedBy,c.CountedBy,c.EvidenceRef,c.Assignee,c.DueAt,c.RecordedAt,a.Id AS AcceptanceId
        FROM dbo.B01E3CashDiscrepancy c WITH(HOLDLOCK)
        JOIN dbo.CashHandoverOffer o WITH(HOLDLOCK)
            ON o.TenantId=c.TenantId AND o.Id=c.OfferId AND o.TripId=c.TripId
        JOIN dbo.Trip t WITH(HOLDLOCK) ON t.TenantId=c.TenantId AND t.Id=c.TripId
        LEFT JOIN dbo.CashHandoverAcceptance a WITH(HOLDLOCK)
            ON a.TenantId=c.TenantId AND a.OfferId=c.OfferId
        WHERE c.TenantId=@Tenant
        """;

    private static Task<bool> ActiveScope(SqlConnection db, SqlTransaction tx, string tenant,
        Guid trip, string actor, string role, CancellationToken ct) =>
        db.ExecuteScalarAsync<bool>(App02a3Sql.Cmd("""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM dbo.App05TripOperator o WITH(HOLDLOCK)
                JOIN dbo.App02ActorRoleGrant g WITH(HOLDLOCK) ON g.TenantId=o.TenantId
                    AND g.ActorId COLLATE Latin1_General_100_BIN2=o.ActorId
                    AND g.RoleCode=@Role AND g.IsActive=1
                WHERE o.TenantId=@Tenant AND o.TripId=@Trip AND o.ActorId=@Actor AND o.IsActive=1
            ) THEN 1 ELSE 0 END)
            """, new { Tenant=tenant,Trip=trip,Actor=actor,Role=role },tx,ct));

    private static async Task<bool> HasRole(SqlConnection db, SqlTransaction tx, string tenant,
        CaseRow row, ClaimsPrincipal user, string actor, string role, CancellationToken ct) =>
        user.HasClaim("synthetic_role",role)
        && (role!=AssigneeRole || string.Equals(actor,row.Assignee,StringComparison.Ordinal))
        && await ActiveScope(db,tx,tenant,row.TripId,actor,role,ct);

    private static async Task<CaseRow> GetCase(SqlConnection db, SqlTransaction tx, string tenant,
        Guid trip, Guid id, CancellationToken ct) =>
        await db.QuerySingleOrDefaultAsync<CaseRow>(App02a3Sql.Cmd(CaseSql + """
            
            AND c.TripId=@Trip AND c.CaseId=@Case
            """,new { Tenant=tenant,Trip=trip,Case=id },tx,ct))
        ?? throw new UnauthorizedAccessException("Current W3C case scope required.");

    private static async Task<ActionRow[]> History(SqlConnection db, SqlTransaction tx, string tenant,
        Guid id, CancellationToken ct) => (await db.QueryAsync<ActionRow>(App02a3Sql.Cmd("""
            SELECT ActionId,CommandId,ActorId,Kind,ParentId,Reason,EvidenceRef,RecordedAt
            FROM dbo.B01E3CashDiscrepancyAction WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND CaseId=@Case ORDER BY EventNo
            """,new { Tenant=tenant,Case=id },tx,ct))).ToArray();

    private static async Task<WorkItem> View(SqlConnection db, SqlTransaction tx, string tenant,
        CaseRow row, ClaimsPrincipal user, string actor, CancellationToken ct)
    {
        var history=await History(db,tx,tenant,row.CaseId,ct);
        var latest=history.LastOrDefault();
        bool assigned=await HasRole(db,tx,tenant,row,user,actor,AssigneeRole,ct);
        bool maker=await HasRole(db,tx,tenant,row,user,actor,MakerRole,ct);
        bool checker=await HasRole(db,tx,tenant,row,user,actor,CheckerRole,ct);
        if (!assigned && !maker && !checker)
            throw new UnauthorizedAccessException("Current W3C case scope required.");
        bool assigneeActive=await ActiveScope(db,tx,tenant,row.TripId,row.Assignee,AssigneeRole,ct);
        bool pending=row.AcceptanceId is null;
        bool whole=row.OfferedAmount>0 && row.OfferedAmount==decimal.Truncate(row.OfferedAmount);
        bool canPropose=pending && whole && assigneeActive && maker && Independent(row,actor)
            && latest is {Kind:Report} && string.Equals(latest.ActorId,row.Assignee,StringComparison.Ordinal);
        bool canApprove=pending && whole && assigneeActive && checker && Independent(row,actor)
            && latest is {Kind:Propose} && !Same(latest.ActorId,actor) && Independent(row,latest.ActorId)
            && await ActiveScope(db,tx,tenant,row.TripId,latest.ActorId,MakerRole,ct)
            && history.Any(a=>a.ActionId==latest.ParentId && a.Kind==Report
                && string.Equals(a.ActorId,row.Assignee,StringComparison.Ordinal));
        var recounts=await Recounts(db,tx,tenant,row.CaseId,ct);
        string state=!pending?"ACCEPTED":latest?.Kind switch
        {
            Report=>"INVESTIGATED",Propose=>"RECOUNT_PROPOSED",
            Approve=>recounts.Any(x=>x.ApprovalId==latest!.ActionId)?"RECOUNT_MISMATCH":"RECOUNT_APPROVED_NOT_RECEIVED",
            _=>"OPEN"
        };
        return new(row,history,recounts,state,pending && assigned,canPropose,canApprove);
    }

    internal static async Task<bool> CanAccess(TenantConnections connections, ClaimsPrincipal user,CancellationToken ct)
    {
        string[] roles=Roles.Where(role=>user.HasClaim("synthetic_role",role)).ToArray();
        if (!Enabled(connections) || roles.Length==0) return false;
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        try
        {
            await using var db=await connections.OpenApp02c4Async(user,ct);
            await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            bool allowed=await db.ExecuteScalarAsync<bool>(App02a3Sql.Cmd("""
                SELECT CONVERT(bit,CASE WHEN EXISTS(
                    SELECT 1 FROM dbo.App05TripOperator o WITH(HOLDLOCK)
                    JOIN dbo.App02ActorRoleGrant g WITH(HOLDLOCK)
                        ON g.TenantId=o.TenantId AND g.ActorId COLLATE Latin1_General_100_BIN2=o.ActorId
                    WHERE o.TenantId=@Tenant AND o.ActorId=@Actor AND o.IsActive=1
                        AND g.IsActive=1 AND g.RoleCode IN @Roles
                ) THEN 1 ELSE 0 END)
                """,new { Tenant=tenant,Actor=actor,Roles=roles },tx,ct));
            await tx.CommitAsync(ct);
            return allowed;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void RequireEnabled(TenantConnections connections,ClaimsPrincipal user)
    {
        string[] roles=user.FindAll("synthetic_role").Select(c=>c.Value).ToArray();
        if (connections.UsesTrialCaseWork)
        {
            if (roles.Length!=1 || !App03TrialCaseIdentity.IsWorkPurpose(roles[0]))
                throw new UnauthorizedAccessException("Explicit signed CASE work identity required.");
        }
        else if (!Enabled(connections) || roles.Any(App03TrialCaseIdentity.IsPurpose))
            throw new UnauthorizedAccessException("Owned ordinary W3C successor required.");
    }

    // The mapped role exists only in this local service principal, after the
    // live SQL provenance/grant/scope check in the very transaction doing work.
    // Do not mutate HttpContext.User or make this role available to other routes.
    private static async Task<(ClaimsPrincipal User,Guid? Trip)> WorkScope(
        TenantConnections connections,SqlConnection db,SqlTransaction tx,ClaimsPrincipal user,
        Guid? requestedTrip,CancellationToken ct)
    {
        if (!connections.UsesTrialCaseWork) return (user,null);
        var scope=await connections.AuthorizeTrialCaseWork(db,tx,user,ct);
        if (requestedTrip.HasValue && requestedTrip.Value!=scope.TripId)
            throw new UnauthorizedAccessException("Signed CASE work trip differs.");
        var claims=user.Claims.Where(c=>c.Type!="synthetic_role")
            .Append(new Claim("synthetic_role",scope.RoleCode));
        return (new ClaimsPrincipal(new ClaimsIdentity(claims,"ScopedTrialCaseWork")),scope.TripId);
    }

    internal static async Task<WorkItem[]> List(TenantConnections connections,ClaimsPrincipal user,CancellationToken ct)
    {
        RequireEnabled(connections,user);
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        await using var db=await connections.OpenApp02c4Async(user,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var scope=await WorkScope(connections,db,tx,user,null,ct);
        user=scope.User;
        string[] roles=Roles.Where(role=>user.HasClaim("synthetic_role",role)).ToArray();
        if (roles.Length==0) throw new UnauthorizedAccessException("W3C work role required.");
        var rows=(await db.QueryAsync<CaseRow>(App02a3Sql.Cmd(CaseSql +
            (scope.Trip.HasValue ? " AND c.TripId=@ScopeTrip " : "") + """
            
            AND EXISTS(SELECT 1 FROM dbo.App05TripOperator s WITH(HOLDLOCK)
                JOIN dbo.App02ActorRoleGrant g WITH(HOLDLOCK)
                    ON g.TenantId=s.TenantId AND g.ActorId COLLATE Latin1_General_100_BIN2=s.ActorId
                WHERE s.TenantId=c.TenantId AND s.TripId=c.TripId AND s.ActorId=@Actor
                    AND s.IsActive=1 AND g.IsActive=1 AND g.RoleCode IN @Roles
                    AND (g.RoleCode<>'trip_assignee' OR c.Assignee=@Actor))
            ORDER BY c.DueAt,c.CaseId
            """,new { Tenant=tenant,Actor=actor,Roles=roles,ScopeTrip=scope.Trip },tx,ct))).ToArray();
        var result=new List<WorkItem>();
        foreach (var row in rows) result.Add(await View(db,tx,tenant,row,user,actor,ct));
        await tx.CommitAsync(ct);
        return result.ToArray();
    }

    internal static async Task<W3CCaseWorkResult> Record(TenantConnections connections,ClaimsPrincipal user,
        W3CCaseWorkInput input,CancellationToken ct)
    {
        RequireEnabled(connections,user);
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        string? role=Role(input.Kind);
        W3CCaseWorkResult Reject(string code) => new("REJECTED",code,input.CommandId,input.CaseId,null,false);
        if (role is null || input.CommandId==Guid.Empty || input.TripId==Guid.Empty || input.CaseId==Guid.Empty
            || !Present(input.Reason,512) || !Present(input.EvidenceRef,256)
            || (input.Kind==Report ? input.ParentId is not null : input.ParentId is null || input.ParentId==Guid.Empty))
            return Reject("W3C_WORK_INPUT_INVALID");
        if (connections.UsesTrialCaseWork
            ? App03TrialCaseIdentity.WorkRole(user.FindFirst("synthetic_role")!.Value)!=role
            : !user.HasClaim("synthetic_role",role))
            throw new UnauthorizedAccessException("W3C work role required.");
        if (connections.UsesTrialCaseWork && !App03TrialCaseIdentity.WorkActorMatchesTrip(user,input.TripId))
            throw new UnauthorizedAccessException("Signed CASE work trip differs.");
        byte[] hash=SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input));
        await using var db=await connections.OpenApp02c4Async(user,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await App02a3Sql.Lock(db,tx,App02a3Sql.IdentityLock(tenant,"W3C-WORK:"+actor,input.CommandId.ToString("N")),ct);
        await App02a3Sql.Lock(db,tx,"APP01C:TRIP:"+tenant+":"+input.TripId.ToString("N"),ct);
        user=(await WorkScope(connections,db,tx,user,input.TripId,ct)).User;
        var row=await GetCase(db,tx,tenant,input.TripId,input.CaseId,ct);
        if (!await HasRole(db,tx,tenant,row,user,actor,role,ct))
            throw new UnauthorizedAccessException("Current W3C case scope required.");
        var previous=await db.QuerySingleOrDefaultAsync<StoredAction>(App02a3Sql.Cmd("""
            SELECT ActionId,CaseId,Kind,PayloadHash FROM dbo.B01E3CashDiscrepancyAction WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND ActorId=@Actor AND CommandId=@Command
            """,new { Tenant=tenant,Actor=actor,Command=input.CommandId },tx,ct));
        if (previous is not null)
        {
            bool match=previous.CaseId==input.CaseId && previous.Kind==input.Kind
                && CryptographicOperations.FixedTimeEquals(previous.PayloadHash,hash);
            await tx.CommitAsync(ct);
            return match?new("APPLIED",previous.Kind,input.CommandId,input.CaseId,previous.ActionId,true)
                :new("CONFLICT","COMMAND_PAYLOAD_CONFLICT",input.CommandId,input.CaseId,null,false);
        }
        var view=await View(db,tx,tenant,row,user,actor,ct);
        bool allowed=input.Kind switch
        {
            Report=>view.CanReport,Propose=>view.CanPropose,Approve=>view.CanApprove,_=>false
        };
        if (!allowed || (input.Kind!=Report && view.History.LastOrDefault()?.ActionId!=input.ParentId))
            return Reject("W3C_WORK_NOT_ELIGIBLE");
        Guid action=Guid.NewGuid();
        await db.ExecuteAsync(App02a3Sql.Cmd($"""
            INSERT dbo.B01E3CashDiscrepancyAction(TenantId,CaseId,ActionId,ActorId,CommandId,PayloadHash,
                Kind,ParentId,Reason,EvidenceRef,RecordedAt)
            VALUES(@Tenant,@Case,@Action,@Actor,@Command,@Hash,@Kind,@ParentId,@Reason,@EvidenceRef,
                TODATETIMEOFFSET({App02c6Clock.SqlUtcNow},'+00:00'))
            """,new { Tenant=tenant,Case=input.CaseId,Action=action,Actor=actor,Command=input.CommandId,
                Hash=hash,input.Kind,input.ParentId,input.Reason,input.EvidenceRef },tx,ct));
        await tx.CommitAsync(ct);
        return new("APPLIED",input.Kind,input.CommandId,input.CaseId,action,false);
    }

    internal static async Task<W3CCaseWorkResult?> Lookup(TenantConnections connections,ClaimsPrincipal user,
        Guid trip,Guid id,Guid command,CancellationToken ct)
    {
        RequireEnabled(connections,user);
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        await using var db=await connections.OpenApp02c4Async(user,ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        if (connections.UsesTrialCaseWork && !App03TrialCaseIdentity.WorkActorMatchesTrip(user,trip))
            throw new UnauthorizedAccessException("Signed CASE work trip differs.");
        user=(await WorkScope(connections,db,tx,user,trip,ct)).User;
        var row=await GetCase(db,tx,tenant,trip,id,ct);
        if (!(await HasRole(db,tx,tenant,row,user,actor,AssigneeRole,ct)
            || await HasRole(db,tx,tenant,row,user,actor,MakerRole,ct)
            || await HasRole(db,tx,tenant,row,user,actor,CheckerRole,ct)))
            throw new UnauthorizedAccessException("Current W3C case scope required.");
        var previous=await db.QuerySingleOrDefaultAsync<StoredAction>(App02a3Sql.Cmd("""
            SELECT ActionId,CaseId,Kind,PayloadHash FROM dbo.B01E3CashDiscrepancyAction WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND ActorId=@Actor AND CommandId=@Command AND CaseId=@Case
            """,new { Tenant=tenant,Actor=actor,Command=command,Case=id },tx,ct));
        if (previous is null) { await tx.CommitAsync(ct); return null; }
        if (Role(previous.Kind) is not string role || !await HasRole(db,tx,tenant,row,user,actor,role,ct))
            throw new UnauthorizedAccessException("Current W3C command scope required.");
        await tx.CommitAsync(ct);
        return new("APPLIED",previous.Kind,command,id,previous.ActionId,true);
    }

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/case-work", (ClaimsPrincipal user,TenantConnections connections,CancellationToken ct) =>
            List(connections,user,ct));
        group.MapPost("/case-work/actions", async (W3CCaseWorkInput input,ClaimsPrincipal user,
            TenantConnections connections,CancellationToken ct) =>
        {
            var result=await Record(connections,user,input,ct);
            return result.Status=="CONFLICT"?Results.Conflict(result):Results.Ok(result);
        });
        group.MapGet("/case-work/{trip:guid}/{id:guid}/commands/{command:guid}", async
            (Guid trip,Guid id,Guid command,ClaimsPrincipal user,TenantConnections connections,CancellationToken ct) =>
                await Lookup(connections,user,trip,id,command,ct) is {} result
                    ? Results.Ok(result) : Results.NotFound());
    }
}
