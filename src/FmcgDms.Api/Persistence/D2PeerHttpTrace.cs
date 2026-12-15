using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Only the explicitly opted-in synthetic hosted CI investigation hosts use this middleware.
// Never log the lookup's path parameters, query, authorization, body or exception text.
internal static class D2PeerHttpTrace
{
    internal const string Header = "X-Fmcg-D2-Peer-Witness";
    internal const string SetupLoadHeader = "X-Fmcg-D2-Setup-Load";

    // Only an explicitly marked Load on the already opt-in CI middleware
    // gets transaction stages. No synchronous sink calls on SQL boundaries.
    private sealed record LoadStage(string Phase, double ElapsedMs, int? SqlNumber);
    private sealed class LoadObservation(long start)
    {
        internal readonly List<LoadStage> Stages = [];
        internal void Mark(string phase, int? sqlNumber)
        {
            if (Stages.Count < 12)
                Stages.Add(new(phase, Stopwatch.GetElapsedTime(start).TotalMilliseconds, sqlNumber));
        }
    }
    private static readonly AsyncLocal<LoadObservation?> Load = new();

    internal static void MarkLoadTransaction(string phase, int? sqlNumber = null)
    {
        if (phase is not ("transaction_started" or "commit_enter" or "commit_returned"
            or "rollback_enter" or "rollback_returned" or "rollback_not_confirmed" or "fault"))
            return;
        // Diagnostic failure must not change the original command.
        try { Load.Value?.Mark(phase, sqlNumber); } catch { }
    }
    internal const string SaleStageHeader = "X-Fmcg-D2-Sale-Stage";
    private sealed record SaleStage(string phase, double elapsedMs, DateTimeOffset utc,
        int? sqlNumber, int? sqlState, int? sqlSeverity);
    private sealed class SaleObservation(long start, int capacity = 24)
    {
        internal readonly List<SaleStage> Stages = [];
        internal int? Spid;
        internal Guid? ClientConnectionId;
        internal bool Truncated;
        internal Guid? CommandId;
        internal string? Tenant;
        internal void Mark(string phase, SqlConnection? db, Exception? fault)
        {
            if (db is not null)
            {
                Spid = db.ServerProcessId;
                ClientConnectionId = db.ClientConnectionId;
            }
            if (Stages.Count >= capacity) { Truncated = true; return; }
            var sql = fault as SqlException;
            Stages.Add(new(phase, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                DateTimeOffset.UtcNow, sql?.Number, sql?.State, sql?.Class));
        }
    }
    private static readonly AsyncLocal<SaleObservation?> Sale = new();

    // In-memory markers and connection properties only; no SQL, file or log
    // I/O at transaction boundaries. Never change the original outcome.
    internal static void MarkSaleTransaction(string phase, SqlConnection? db = null, Exception? fault = null)
    {
        if (phase is not ("connection_open" or "transaction_started" or "validate_enter"
            or "delivery_batch_enter" or "delivery_batch_returned" or "validate_returned"
            or "commit_enter" or "commit_returned" or "rollback_enter" or "rollback_returned"
            or "rollback_not_confirmed" or "fault" or "request_fault")) return;
        try { Sale.Value?.Mark(phase, db, fault); } catch { }
    }

    internal const string ConfirmStageHeader = "X-Fmcg-C2-Confirm-Stage";
    private static readonly AsyncLocal<SaleObservation?> Confirm = new();

    // Fixed labels and in-memory timestamps only. No query or sink I/O here.
    internal static void MarkConfirmTransaction(string phase, SqlConnection? db = null, Exception? fault = null)
    {
        if (phase is not ("connection_open"
            or "transaction_started"
            or "rollback_not_confirmed"
            or "fault"
            or "request_fault"
            or "draft_read_enter"
            or "draft_read_returned"
            or "trip_read_enter"
            or "trip_read_returned"
            or "selection_read_enter"
            or "selection_read_returned"
            or "selection_binding_enter"
            or "selection_binding_returned"
            or "lines_read_enter"
            or "lines_read_returned"
            or "clock_enter"
            or "clock_returned"
            or "policy_read_enter"
            or "policy_read_returned"
            or "order_batch_enter"
            or "order_batch_returned"
            or "source_enter"
            or "source_returned"
            or "confirmation_insert_enter"
            or "confirmation_insert_returned"
            or "source_line_enter"
            or "source_line_returned"
            or "line_batch_enter"
            or "line_batch_returned"
            or "role_enter"
            or "role_returned"
            or "command_lock_enter"
            or "command_lock_returned"
            or "command_lookup_enter"
            or "command_lookup_returned"
            or "command_insert_enter"
            or "command_insert_returned"
            or "apply_enter"
            or "apply_returned"
            or "complete_enter"
            or "complete_returned"
            or "commit_enter"
            or "commit_returned"
            or "rollback_enter"
            or "rollback_returned")) return;
        try { Confirm.Value?.Mark(phase, db, fault); } catch { }
    }

    // One immutable callback marker, separate from the transaction stage list:
    // RequestAborted can fire on another thread. It observes cancellation, not its cause.
    private sealed record ShipToAbortMark(double elapsedMs, DateTimeOffset utc);
    private sealed class ShipToAbortObservation(long start)
    {
        internal bool Registered { get; private set; }
        internal bool AlreadyRequestedAtRegistration { get; private set; }
        private ShipToAbortMark? callback;
        internal ShipToAbortMark? Callback => Volatile.Read(ref callback);

        internal CancellationTokenRegistration Register(CancellationToken token)
        {
            AlreadyRequestedAtRegistration = token.IsCancellationRequested;
            try
            {
                var registration = token.UnsafeRegister(static state => ((ShipToAbortObservation)state!).Mark(), this);
                Registered = true;
                return registration;
            }
            catch { return default; }
        }

        private void Mark()
        {
            try
            {
                Interlocked.CompareExchange(ref callback,
                    new ShipToAbortMark(Stopwatch.GetElapsedTime(start).TotalMilliseconds, DateTimeOffset.UtcNow), null);
            }
            catch { /* Diagnostic failure must not change cancellation. */ }
        }
    }

    private static readonly AsyncLocal<SaleObservation?> ShipTo = new();
    internal const string ShipToStageHeader = "X-Fmcg-C1-ShipTo-Stage";

    internal static void BindShipToCommand(Guid commandId, string tenant)
    {
        try
        {
            if (ShipTo.Value is { } observation && commandId != Guid.Empty && (tenant is "tenant-a" or "tenant-b"))
            {
                observation.CommandId = commandId;
                observation.Tenant = tenant;
            }
        }
        catch { }
    }

    // In-memory timestamps and connection identity only. No extra SQL or sink I/O.
    internal static void MarkShipToTransaction(string phase, SqlConnection? db = null, Exception? fault = null)
    {
        if (phase is not ("connection_open" or "transaction_started" or "role_enter" or "role_returned"
            or "command_lock_enter" or "command_lock_returned" or "command_lookup_enter" or "command_lookup_returned"
            or "decide_enter" or "decide_returned" or "command_insert_enter" or "command_insert_returned"
            or "apply_enter" or "apply_returned" or "commit_enter" or "commit_returned" or "fault" or "request_fault"))
            return;
        try { ShipTo.Value?.Mark(phase, db, fault); } catch { }
    }

    private const string Sales = "/api/synthetic/app02d2/sales";

    internal static string? Route(string method, string? path)
    {
        if (HttpMethods.IsPost(method)) return path switch
            {
                "/api/synthetic/app02d2/sales" => "D2_POST",
                "/api/synthetic/app02c1/ship-to-selections" => "C1_SHIP_TO",
                "/api/synthetic/app02c2/drafts" => "C2_DRAFT",
                "/api/synthetic/app02c2/confirm" => "C2_CONFIRM",
                "/api/synthetic/app02c2/reserve" => "C2_RESERVE",
                "/api/synthetic/app02d1/quota" => "D1_QUOTA",
                "/api/synthetic/app02d1/credit" => "D1_CREDIT",
                "/api/synthetic/app02d1/load" => "D1_LOAD",
                "/api/synthetic/app02c3/load" => "C3_LOAD",
                _ => null
            };
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c1/session") return "C1_SESSION";
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c2/session") return "C2_SESSION";
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02d2/trips") return "D2_TRIPS";
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c4/trips") return "C4_TRIPS";
        const string c4Trips = "/api/synthetic/app02c4/trips/";
        if (HttpMethods.IsGet(method) && path is not null && path.StartsWith(c4Trips, StringComparison.Ordinal))
        {
            string[] c4 = path[c4Trips.Length..].Split('/');
            if (c4.Length == 2 && Guid.TryParseExact(c4[0], "D", out _))
                return c4[1] switch { "lines" => "C4_LINES", "ar" => "C4_AR", "cases" => "C4_CASES", _ => null };
        }
        if (!HttpMethods.IsGet(method) || path is null ||
            !path.StartsWith(Sales + "/", StringComparison.Ordinal)) return null;
        string[] parts = path[(Sales.Length + 1)..].Split('/');
        return parts.Length == 2 && parts.All(p => p.Length != 0) ? "D2_LOOKUP" : null;
    }

    internal static async Task Observe(HttpContext context, Func<Task> next, Action<string> write, bool saleWitness = false, bool confirmWitness = false, bool shipToWitness = false)
    {
        string? route = Route(context.Request.Method, context.Request.Path.Value);
        if (route is null || !context.Request.Headers.TryGetValue(Header, out var values) ||
            values.Count != 1 || !Guid.TryParseExact(values.ToString(), "N", out var parsed) ||
            parsed.ToString("N") != values.ToString())
        {
            await next();
            return;
        }

        string id = parsed.ToString("N");
        long start = Stopwatch.GetTimestamp();
        var prior = Load.Value;
        var load = route == "D1_LOAD" && context.Request.Headers[SetupLoadHeader].Count == 1
            && context.Request.Headers[SetupLoadHeader].ToString() == "1" ? new LoadObservation(start) : null;
        Load.Value = load;
        var priorSale = Sale.Value;
        var sale = saleWitness && route == "D2_POST" && context.Request.Headers[SaleStageHeader].Count == 1
            && context.Request.Headers[SaleStageHeader].ToString() == "1" ? new SaleObservation(start) : null;
        Sale.Value = sale;
        var priorConfirm = Confirm.Value;
        var confirm = confirmWitness && route == "C2_CONFIRM" && context.Request.Headers[ConfirmStageHeader].Count == 1
            && context.Request.Headers[ConfirmStageHeader].ToString() == "1" ? new SaleObservation(start, 96) : null;
        Confirm.Value = confirm;
        var priorShipTo = ShipTo.Value;
        var shipTo = shipToWitness && route == "C1_SHIP_TO" && context.Request.Headers[ShipToStageHeader].Count == 1
            && context.Request.Headers[ShipToStageHeader].ToString() == "1" ? new SaleObservation(start, 32) : null;
        ShipTo.Value = shipTo;
        var shipToAbort = shipTo is null ? null : new ShipToAbortObservation(start);
        var shipToAbortRegistration = shipToAbort?.Register(context.RequestAborted) ?? default;
        Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "start",
            apiPid = Environment.ProcessId, utc = DateTimeOffset.UtcNow });
        bool faulted = true;
        try { await next(); faulted = false; }
        catch (Exception ex) { MarkSaleTransaction("request_fault", fault: ex); MarkConfirmTransaction("request_fault", fault: ex); MarkShipToTransaction("request_fault", fault: ex); throw; }
        finally
        {
            Load.Value = prior;
            Sale.Value = priorSale;
            Confirm.Value = priorConfirm;
            ShipTo.Value = priorShipTo;
            // Stop the callback before taking its immutable terminal snapshot.
            // No I/O or transaction action is performed by the callback.
            try { shipToAbortRegistration.Dispose(); } catch { }
            if (shipTo is not null)
                Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                    utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, faulted,
                    shipToTransaction = new { commandId = shipTo.CommandId, tenant = shipTo.Tenant,
                        spid = shipTo.Spid, clientConnectionId = shipTo.ClientConnectionId,
                        truncated = shipTo.Truncated, stages = shipTo.Stages.ToArray(),
                        abortWitness = new { registered = shipToAbort!.Registered,
                            alreadyRequestedAtRegistration = shipToAbort.AlreadyRequestedAtRegistration,
                            callback = shipToAbort.Callback } } });
            else if (confirm is not null)
                Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                    utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, faulted,
                    confirmTransaction = new { spid = confirm.Spid, clientConnectionId = confirm.ClientConnectionId,
                        truncated = confirm.Truncated, stages = confirm.Stages.ToArray() } });
            else if (sale is not null)
                Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                    utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, faulted,
                    saleTransaction = new { spid = sale.Spid, clientConnectionId = sale.ClientConnectionId,
                        truncated = sale.Truncated, stages = sale.Stages.ToArray() } });
            else if (load is null)
                Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                    utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, faulted });
            else
                Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                    utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, faulted,
                    loadTransaction = load.Stages.Select(s => new { phase = s.Phase, elapsedMs = s.ElapsedMs, sqlNumber = s.SqlNumber }).ToArray() });
        }

        void Emit(object row)
        {
            try { write("D2_PEER_HTTP " + JsonSerializer.Serialize(row)); }
            catch { /* Never change the business outcome. */ }
        }
    }
}
