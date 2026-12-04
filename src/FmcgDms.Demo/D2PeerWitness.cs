using System.Diagnostics;
using System.Text.Json;

namespace FmcgDms.Demo;

// Diagnostic only; owned LocalDB scratch, read-only DMV observations, no business retry.
// Temporal SQL brackets do NOT establish a unique HTTP-to-SPID mapping.
internal sealed partial class D2PeerWitness : IAsyncDisposable
{
    private readonly string output, source, runId, direction;
    private readonly Func<(int ApiPid, int VitePid)> pids;
    private readonly DevSqlObserver?[] observers;
    private int ordinal;
    private string phase = "initial";
    private readonly AsyncLocal<string?> parentId = new();

    internal bool IsSetup => direction == "setup";
    internal bool HasBothObservers => observers.Length == 2 && observers.All(x => x is not null);

    internal static bool Enabled => DevSqlObserver.Hosted &&
        Environment.GetEnvironmentVariable("FMCG_D2_PEER_WITNESS") == "1";

    private D2PeerWitness(string output, string source, DemoRun run, string scope,
        Func<(int ApiPid, int VitePid)> pids, DevSqlObserver?[] observers)
    {
        this.output = output; this.source = source; runId = run.Id; this.pids = pids;
        direction = scope; this.observers = observers;
    }

    internal static async Task<D2PeerWitness?> TryStart(string root, string source, DemoRun run,
        string profile, string scope, Func<(int ApiPid, int VitePid)>? pids, CancellationToken ct)
    {
        if (!Enabled || pids is null) return null;
        string? output = DevSqlObserver.EvidenceDirectory(root, run.Id, profile, scope, create: true);
        if (output is null) return null;
        var observers = await Task.WhenAll(DemoRun.Tenants.Select(tenant =>
            DevSqlObserver.Start(root, source, run.Id, profile, scope, tenant, ct)));
        var witness = new D2PeerWitness(output, source, run, scope, pids, observers);
        witness.Write($"d2-peer-{scope}-startup.json", new { schema = "D2_PEER_STARTUP_V1",
            source, runId = run.Id, direction = scope, profile, utc = DateTimeOffset.UtcNow,
            tenantAStarted = observers[0] is not null, tenantBStarted = observers[1] is not null });
        if (profile == "app02c4" && scope == "browser")
        {
            try
            {
                var pid = pids();
                witness.Write("c4-host.json", new { schema = "C4_CONNECT_HOST_V1",
                    source, runId = run.Id, profile, scope, utc = DateTimeOffset.UtcNow,
                    apiPid = pid.ApiPid, vitePid = pid.VitePid });
            }
            catch { SafeNotice(); }
        }
        return witness;
    }

    internal void SelectPhase(string value)
    {
        if (!DevSqlObserverProtocol.IsD2Phase(value)) return;
        phase = value;
        Interlocked.Exchange(ref ordinal, 0);
        F232Stage(value);
    }

    internal sealed record Ticket(string Id, string Tenant, string Route, string CasePhase, int Ordinal, int ApiPid, int VitePid, string? ParentId,
        DateTimeOffset StartedUtc, long Stamp, double TimeoutMs);

    internal Ticket? Begin(string tenant, HttpRequestMessage request, TimeSpan timeout,
        object? command = null, string? role = null, string? casePhase = null, string? label = null)
    {
        try
        {
            // Includes the existing C/D HTTP requests while building both PeerCase fixtures.
            string? path = request.RequestUri?.AbsolutePath;
            string? route = request.Method == HttpMethod.Post ? path switch
            {
                "/api/synthetic/app02d2/sales" => "D2_POST",
                "/drop-ack" when request.RequestUri?.IsLoopback == true => "LOCAL_DROP_ACK",
                "/api/synthetic/app02c1/ship-to-selections" => "C1_SHIP_TO",
                "/api/synthetic/app02c2/drafts" => "C2_DRAFT",
                "/api/synthetic/app02c2/confirm" => "C2_CONFIRM",
                "/api/synthetic/app02c2/reserve" => "C2_RESERVE",
                "/api/synthetic/app02d1/quota" => "D1_QUOTA",
                "/api/synthetic/app02d1/credit" => "D1_CREDIT",
                "/api/synthetic/app02d1/load" => "D1_LOAD",
                "/api/synthetic/app02c3/load" => "C3_LOAD",
                _ => null
            }
                : request.Method == HttpMethod.Get && path == "/api/synthetic/app02c1/session" ? "C1_SESSION"
                : request.Method == HttpMethod.Get && path?.StartsWith("/api/synthetic/app02d2/sales/", StringComparison.Ordinal) == true
                    && path["/api/synthetic/app02d2/sales/".Length..].Split('/') is { Length: 2 } parts
                    && parts.All(p => p.Length != 0) ? "D2_LOOKUP" : null;
            if (route is null || tenant is not ("tenant-a" or "tenant-b")) return null;
            var pid = pids();
            string id = Guid.NewGuid().ToString("N");
            if (!request.Headers.TryAddWithoutValidation("X-Fmcg-D2-Peer-Witness", id)) return null;
            if (F232OldBalances && route == "D2_POST")
                request.Headers.TryAddWithoutValidation("X-Fmcg-D2-Sale-Stage", "1");
            int index = Interlocked.Increment(ref ordinal);
            string selectedPhase = F232Target && casePhase is not null && DevSqlObserverProtocol.IsD2Phase(casePhase)
                ? casePhase : phase;
            var ticket = new Ticket(id, tenant, route, selectedPhase, index, pid.ApiPid, pid.VitePid, parentId.Value,
                DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), timeout.TotalMilliseconds);
            Write($"d2-peer-{direction}-{id}-start.json", new { schema = "D2_PEER_CLIENT_V1", phase = "start",
                source, runId, direction, id, tenant, route, casePhase = selectedPhase, ordinal = index, apiPid = pid.ApiPid,
                vitePid = pid.VitePid, parentId = ticket.ParentId, startedUtc = ticket.StartedUtc, timeoutMs = ticket.TimeoutMs });
            F232Start(ticket, command, role, label);
            return ticket;
        }
        catch { SafeNotice(); return null; }
    }

    internal void End(Ticket? ticket, int? status, Exception? failure, CancellationToken caller)
    {
        if (ticket is null) return;
        string outcome = failure switch
        {
            null => "RESPONSE_PARSED",
            OperationCanceledException when caller.IsCancellationRequested => "CALLER_CANCELLED",
            OperationCanceledException ex when ex.InnerException is TimeoutException => "HTTP_TIMEOUT",
            OperationCanceledException => "CANCELLED_UNKNOWN",
            HttpRequestException ex when ex.StatusCode.HasValue => "HTTP_STATUS_FAILURE",
            HttpRequestException => "HTTP_TRANSPORT_FAILURE",
            _ when status.HasValue => "RESPONSE_PROCESSING_FAILURE",
            _ => "UNEXPECTED_FAILURE"
        };
        Write($"d2-peer-{direction}-{ticket.Id}-end.json", new { schema = "D2_PEER_CLIENT_V1", phase = "end",
            source, runId, direction, id = ticket.Id, tenant = ticket.Tenant, route = ticket.Route,
            casePhase = ticket.CasePhase, ordinal = ticket.Ordinal, apiPid = ticket.ApiPid, vitePid = ticket.VitePid,
            parentId = ticket.ParentId,
            startedUtc = ticket.StartedUtc, endedUtc = DateTimeOffset.UtcNow,
            elapsedMs = Stopwatch.GetElapsedTime(ticket.Stamp).TotalMilliseconds,
            timeoutMs = ticket.TimeoutMs, status, outcome, callerCancelled = caller.IsCancellationRequested });
    }

    internal async Task ObserveAckProxy(HttpContext context, Func<Task> next)
    {
        string? prior = parentId.Value;
        string? id = context.Request.Headers["X-Fmcg-D2-Peer-Witness"].ToString();
        if (!Guid.TryParseExact(id, "N", out var parsed) || parsed.ToString("N") != id)
        { await next(); return; }
        parentId.Value = id;
        Emit("start");
        try { await next(); }
        finally { Emit("end"); parentId.Value = prior; }

        void Emit(string phase)
        {
            try { Console.WriteLine("D2_LOCAL_ACK " + JsonSerializer.Serialize(new { schema = "D2_LOCAL_ACK_V1",
                id, phase, pid = Environment.ProcessId, utc = DateTimeOffset.UtcNow })); } catch { SafeNotice(); }
        }
    }

    internal void Mark(string milestone)
    {
        if (milestone is not ("restart-start" or "restart-end") &&
            !(DevSqlObserverProtocol.IsD2RollbackPhase(phase) && milestone is ("phase-start" or "phase-end"))) return;
        Write($"d2-peer-{direction}-{phase}-{milestone}.json", new { schema = "D2_PEER_PHASE_V1",
            source, runId, direction, casePhase = phase, milestone, utc = DateTimeOffset.UtcNow });
    }

    // Called only after successful initialization and observer disposal.
    // A missing witness is not allowed to certify a successful scenario.
    internal void RequireSetupInventory()
    {
        if (!IsSetup || !HasBothObservers) throw new InvalidOperationException("D2 setup observer inventory incomplete.");
        var starts = Directory.GetFiles(output, "d2-setup-load-*-start.json");
        var ends = Directory.GetFiles(output, "d2-setup-load-*-outcome.json");
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(output, "d2-peer-setup-*-start.json"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var row = doc.RootElement;
            if (row.GetProperty("route").GetString() == "D1_LOAD")
            {
                string id = row.GetProperty("id").GetString()!;
                if (!expected.Add(id)) throw new InvalidOperationException("Duplicate setup Load correlation.");
            }
        }
        // D2 Initialize seeds one upgrade and six browser scenes per tenant.
        // Each of those fourteen scenes has the original B10/B20 Load pair.
        if (expected.Count != 28 || starts.Length != expected.Count || ends.Length != expected.Count)
            throw new InvalidOperationException("D2 setup Load receipt inventory incomplete.");
        var tenants = new HashSet<string>(StringComparer.Ordinal);
        var intervals = new List<(string Tenant, DateTimeOffset Sent, DateTimeOffset Terminal)>();
        var commandKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in expected)
        {
            using var start = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"d2-setup-load-{id}-start.json")));
            using var end = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"d2-setup-load-{id}-outcome.json")));
            using var client = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"d2-peer-setup-{id}-end.json")));
            var s = start.RootElement; var e = end.RootElement; var c = client.RootElement;
            string tenant = s.GetProperty("tenant").GetString()!;
            tenants.Add(tenant);
            var sent = e.GetProperty("sentUtc").GetDateTimeOffset();
            var terminal = e.GetProperty("terminalUtc").GetDateTimeOffset();
            intervals.Add((tenant, sent, terminal));
            string commandKey = tenant + "/" + s.GetProperty("producer").GetString() + "/" + s.GetProperty("commandId").GetString();
            if (!commandKeys.Add(commandKey) || terminal < sent ||
                s.GetProperty("before").GetProperty("endedUtc").GetDateTimeOffset() > sent ||
                e.GetProperty("after").GetProperty("startedUtc").GetDateTimeOffset() < terminal ||
                s.GetProperty("producer").GetString() != e.GetProperty("producer").GetString() ||
                s.GetProperty("sourceNumber").GetString() != e.GetProperty("sourceNumber").GetString() ||
                c.GetProperty("source").GetString() != source || c.GetProperty("runId").GetString() != runId)
                throw new InvalidOperationException("D2 setup Load source/time identity mismatch.");
            if (s.GetProperty("correlationId").GetString() != id || e.GetProperty("correlationId").GetString() != id ||
                c.GetProperty("id").GetString() != id || c.GetProperty("route").GetString() != "D1_LOAD" ||
                e.GetProperty("tenant").GetString() != tenant || c.GetProperty("tenant").GetString() != tenant ||
                s.GetProperty("source").GetString() != source || e.GetProperty("source").GetString() != source ||
                s.GetProperty("runId").GetString() != runId || e.GetProperty("runId").GetString() != runId ||
                s.GetProperty("commandId").GetString() != e.GetProperty("commandId").GetString() ||
                e.GetProperty("exactResponse").GetBoolean() != true || c.GetProperty("status").GetInt32() != 200)
                throw new InvalidOperationException("D2 setup Load correlation mismatch.");
        }
        if (!tenants.SetEquals(new[] { "tenant-a", "tenant-b" }))
            throw new InvalidOperationException("D2 setup Load tenant inventory incomplete.");
        foreach (string tenant in tenants)
        {
            using var startup = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"d2-peer-setup-{tenant}-observer.json")));
            using var cleanup = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, $"d2-peer-setup-{tenant}-cleanup.json")));
            if (intervals.Count(x => x.Tenant == tenant) != 14 ||
                startup.RootElement.GetProperty("source").GetString() != source ||
                startup.RootElement.GetProperty("runId").GetString() != runId ||
                startup.RootElement.GetProperty("tenant").GetString() != tenant ||
                cleanup.RootElement.GetProperty("source").GetString() != source ||
                cleanup.RootElement.GetProperty("runId").GetString() != runId ||
                cleanup.RootElement.GetProperty("tenant").GetString() != tenant ||
                startup.RootElement.GetProperty("status").GetString() != "ready" ||
                cleanup.RootElement.GetProperty("cleanup").GetString() == "unconfirmed" ||
                cleanup.RootElement.GetProperty("exitCode").GetInt32() != 0)
                throw new InvalidOperationException("D2 setup SQL observer incomplete.");
            bool usable = false, ended = false, started = false;
            var sampleTimes = new List<DateTimeOffset>();
            foreach (string line in File.ReadLines(Path.Combine(output, $"d2-peer-setup-{tenant}-sql.ndjson")))
            {
                using var row = JsonDocument.Parse(line);
                var v = row.RootElement;
                string? kind = v.GetProperty("event").GetString();
                if (kind == "start")
                    started = v.GetProperty("source").GetString() == source &&
                        v.GetProperty("runId").GetString() == runId &&
                        v.GetProperty("tenant").GetString() == tenant;
                if (kind == "sample")
                {
                    if (v.GetProperty("truncated").GetBoolean()) throw new InvalidOperationException("D2 setup SQL sample truncated.");
                    usable = true;
                    sampleTimes.Add(v.GetProperty("utc").GetDateTimeOffset());
                }
                if (kind is "sampleUnavailable" or "unavailable")
                    throw new InvalidOperationException("D2 setup SQL sample unavailable.");
                if (kind == "stop")
                    ended = v.GetProperty("reason").GetString() == "parentEnded" &&
                        v.GetProperty("finalSampleStatus").GetString() == "usable";
            }
            if (!started || !usable || !ended ||
                intervals.Where(x => x.Tenant == tenant).Any(x =>
                    !sampleTimes.Any(t => t <= x.Sent) || !sampleTimes.Any(t => t >= x.Terminal)))
                throw new InvalidOperationException("D2 setup SQL sample inventory incomplete.");
        }
        Write("d2-setup-inventory.json", new { schema = "D2_SETUP_INVENTORY_V1", source, runId,
            loadCount = expected.Count, correlations = expected.Order().ToArray(), tenants = tenants.Order().ToArray() });
        if (!File.Exists(Path.Combine(output, "d2-setup-inventory.json")))
            throw new InvalidOperationException("D2 setup inventory receipt missing.");
    }

    public async ValueTask DisposeAsync()
    {
        // Each managed child has its own 4+2+2-second bounded reap. Unconfirmed
        // termination fences scratch removal, not merely a cancellation request.
        await Task.WhenAll(observers.Where(x => x is not null).Select(x => x!.DisposeAsync().AsTask()));
    }

    private void Write(string filename, object row)
    {
        try
        {
            using var file = File.Open(Path.Combine(output, filename), FileMode.CreateNew);
            JsonSerializer.Serialize(file, row);
        }
        catch { SafeNotice(); }
    }

    private static void SafeNotice()
    {
        try { Console.Error.WriteLine("D2 peer diagnostic evidence unavailable."); } catch { }
    }
}
