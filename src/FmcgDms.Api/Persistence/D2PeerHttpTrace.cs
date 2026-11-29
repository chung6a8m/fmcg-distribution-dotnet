using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Only the explicitly opted-in synthetic hosted CI investigation hosts use this middleware.
// Never log the lookup's path parameters, query, authorization, body or exception text.
internal static class D2PeerHttpTrace
{
    internal const string Header = "X-Fmcg-D2-Peer-Witness";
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
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c2/catalog") return "C2_CATALOG";
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c2/orders") return "C2_ORDERS";
        if (HttpMethods.IsGet(method) && path == "/api/synthetic/app02c3/trips") return "C3_TRIPS";
        const string c3Trips = "/api/synthetic/app02c3/trips/";
        if (HttpMethods.IsGet(method) && path is not null && path.StartsWith(c3Trips, StringComparison.Ordinal))
        {
            string[] parts3 = path[c3Trips.Length..].Split('/');
            if (parts3.Length == 2 && parts3[1] == "rights" && Guid.TryParseExact(parts3[0], "D", out _))
                return "C3_RIGHTS";
        }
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

    internal static async Task Observe(HttpContext context, Func<Task> next, Action<string> write)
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
        Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "start",
            apiPid = Environment.ProcessId, utc = DateTimeOffset.UtcNow });
        bool faulted = true;
        int? sqlNumber = null, sqlState = null, sqlSeverity = null;
        try { await next(); faulted = false; }
        catch (SqlException ex)
        {
            sqlNumber = ex.Number; sqlState = ex.State; sqlSeverity = ex.Class;
            throw;
        }
        finally
        {
            Emit(new { schema = "D2_PEER_API_V1", id, route, phase = "end", apiPid = Environment.ProcessId,
                utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                status = context.Response.StatusCode, responseStarted = context.Response.HasStarted,
                requestAborted = context.RequestAborted.IsCancellationRequested, faulted,
                sqlNumber, sqlState, sqlSeverity });
        }

        void Emit(object row)
        {
            try { write("D2_PEER_HTTP " + JsonSerializer.Serialize(row)); }
            catch { /* Never change the business outcome. */ }
        }
    }
}
