using System.Globalization;
using System.Xml.Linq;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Tests;

internal sealed record Rel75Edge(int OwnerSpid, int WaiterSpid, string OwnerMode, string WaiterMode);
internal sealed record Rel75Resource(string Kind, string Table, long? HobtId, Rel75Edge[] Edges);
internal sealed record Rel75Graph(int HostPid, int DatabaseId, int[] Spids, int[] VictimSpids, Rel75Resource[] Resources, bool Cycle)
{
    public long? EventUtcMs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int[]? ObserverSpids { get; init; }
}
internal sealed record Rel75XeObservation(int DatabaseId, long TotalEventsProcessed, long EventCount,
    long TargetDroppedCount, int SessionDroppedEvents, int SessionDroppedBuffers,
    int LargestDroppedEventSize, int UnprojectedReports, bool Truncated, Rel75Graph[] Graphs, int ParsedEventCount)
{
    // Only the dedicated observer investigation classifies a second nonce-owned DB.
    // Foreign or unprojectable graphs still fail closed.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Rel75Graph[]? OtherOwnedDatabaseGraphs { get; init; }

    public bool Complete => !Truncated && TotalEventsProcessed == EventCount && TargetDroppedCount == 0
        && SessionDroppedEvents == 0 && SessionDroppedBuffers == 0 && LargestDroppedEventSize == 0
        && UnprojectedReports == 0 && Graphs.LongLength + (OtherOwnedDatabaseGraphs?.LongLength ?? 0) == EventCount && ParsedEventCount == EventCount;
}

/// <summary>Project the engine's XML witness in memory; never persist XML, input
/// buffers, SQL text, host names, resource keys, file paths or arbitrary attributes.</summary>
internal static class Rel75DeadlockWitness
{
    private static readonly string[] Modes =
        ["S", "U", "X", "IS", "IU", "IX", "SIX", "SIU", "UIX", "Sch-S", "Sch-M",
        "RangeS-S", "RangeS-U", "RangeI-N", "RangeI-S", "RangeI-U", "RangeI-X",
        "RangeX-S", "RangeX-U", "RangeX-X", "BU", "NL"];
    private static readonly string[] Kinds =
        ["keylock", "pagelock", "objectlock", "ridlock", "applicationlock",
        "exchangeEvent", "metadatalock", "rowgrouplock", "hobtlock"];
    private static readonly string[] Tables =
        ["App02EventReceipt", "App02EventProgress", "App02ActorRoleGrant",
        "App02AcceptanceApplication", "App02OutboxMessage", "App02OutboxDelivery",
        "App02SyntheticConsumerInbox", "CashHandoverOffer", "BusinessSource",
        "BusinessCommand", "CashierCountEvidence", "Trip", "LedgerEffect"];

    internal static Rel75Graph[] Project(string xml, int dbId, int hostPid)
    {
        if (xml.Length > 4_000_000) throw new InvalidOperationException("REL75_XE_LIMIT");
        return XDocument.Parse(xml).Descendants("deadlock")
            .Select(g => ProjectOne(g, dbId, hostPid))
            .OfType<Rel75Graph>().ToArray();
    }

    // Read the complete bounded buffer once for all observed child PIDs.
    // No unprojectable/evicted/dropped report is silently converted into zero events.
    internal static Rel75XeObservation ProjectBuffer(string xml, int dbId, int[] hostPids,
        int droppedEvents, int droppedBuffers, int largestDroppedEventSize, int? observerPid = null,
        int? otherOwnedDatabaseId = null)
    {
        if (xml.Length > 4_000_000) throw new InvalidOperationException("REL75_XE_LIMIT");
        XElement root = XDocument.Parse(xml).Root
            ?? throw new InvalidOperationException("REL75_XE_ROOT_MISSING");
        if (root.Name.LocalName != "RingBufferTarget")
            throw new InvalidOperationException("REL75_XE_WRONG_TARGET");
        long Count(string key) => long.TryParse((string?)root.Attribute(key),
            NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n >= 0
            ? n : throw new InvalidOperationException("REL75_XE_COUNTER_MISSING");
        string? truncated = (string?)root.Attribute("truncated");
        if (truncated is not ("0" or "1"))
            throw new InvalidOperationException("REL75_XE_TRUNCATION_UNKNOWN");
        long total = Count("totalEventsProcessed"), count = Count("eventCount"), dropped = Count("droppedCount");
        var events = root.Elements("event").ToArray();
        var graphs = new List<Rel75Graph>();
        var otherGraphs = new List<Rel75Graph>();
        if (otherOwnedDatabaseId == dbId || otherOwnedDatabaseId is <= 0)
            throw new InvalidOperationException("REL75_INVALID_OTHER_DB");
        int unprojected = 0;

        Rel75Graph? ForDatabase(XElement graph, int id)
        {
            var candidates = hostPids.Distinct().Select(pid => ProjectOne(graph, id, pid, observerPid))
                .OfType<Rel75Graph>().ToArray();
            if (candidates.Length == 1 && candidates[0].Cycle) return candidates[0];
            if (observerPid is not int observer || candidates.Length != 0) return null;
            // Also preserve a real single-process graph in the owned DB. It is
            // not evidence of the hypothesized observer/worker cycle.
            var singles = hostPids.Append(observer).Distinct().Select(pid => ProjectOne(graph, id, pid))
                .OfType<Rel75Graph>().Where(x => x.Cycle).ToArray();
            if (singles.Length != 1) return null;
            var single = singles[0];
            return single.HostPid == observer ? single with { ObserverSpids = single.Spids } : single;
        }

        foreach (var e in events)
        {
            var deadlocks = e.Descendants("deadlock").ToArray();
            if ((string?)e.Attribute("name") != "xml_deadlock_report" || deadlocks.Length != 1
                || !DateTimeOffset.TryParse((string?)e.Attribute("timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var timestamp))
            { unprojected++; continue; }
            var own = ForDatabase(deadlocks[0], dbId);
            var other = otherOwnedDatabaseId is int peer ? ForDatabase(deadlocks[0], peer) : null;
            if ((own is null) == (other is null))
            { unprojected++; continue; }
            if (own is not null) graphs.Add(own with { EventUtcMs = timestamp.ToUnixTimeMilliseconds() });
            else otherGraphs.Add(other! with { EventUtcMs = timestamp.ToUnixTimeMilliseconds() });
        }
        return new(dbId, total, count, dropped, droppedEvents, droppedBuffers,
            largestDroppedEventSize, unprojected, truncated == "1", graphs.ToArray(), events.Length)
        {
            OtherOwnedDatabaseGraphs = otherOwnedDatabaseId.HasValue ? otherGraphs.ToArray() : null
        };
    }

    private static int Number(XElement e, string name) =>
        int.TryParse((string?)e.Attribute(name), out int value) ? value : -1;

    private static string Mode(XElement node) =>
        Modes.FirstOrDefault(m => m == (string?)node.Attribute("mode")) ?? "OTHER";

    private static Rel75Graph? ProjectOne(XElement graph, int dbId, int hostPid, int? observerPid = null)
    {
        var processes = graph.Element("process-list")?.Elements("process").ToArray() ?? [];
        // Existing A11 witnesses remain single-PID. Only the due-recovery observer
        // witness explicitly admits the test PID and requires both PIDs in the same owned DB.
        if (processes.Length is < 2 or > 32
            || processes.Any(p => Number(p, "currentdb") != dbId
                || (Number(p, "hostpid") != hostPid && Number(p, "hostpid") != observerPid)
                || Number(p, "spid") <= 0
                || string.IsNullOrEmpty((string?)p.Attribute("id"))))
            return null;
        if (observerPid.HasValue && (observerPid == hostPid
            || !processes.Any(p => Number(p, "hostpid") == observerPid)
            || !processes.Any(p => Number(p, "hostpid") == hostPid))) return null;
        var ids = processes.Select(p => p.Attribute("id")!.Value).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) return null;
        var spids = processes.ToDictionary(p => p.Attribute("id")!.Value, p => Number(p, "spid"));
        int Resolve(XElement node) => spids.GetValueOrDefault((string?)node.Attribute("id") ?? "", -1);
        var victims = graph.Element("victim-list")?.Elements("victimProcess").Select(Resolve).ToArray() ?? [];
        if (victims.Length == 0 || victims.Any(x => x < 0)) return null;
        var resources = new List<Rel75Resource>();
        foreach (var resource in graph.Element("resource-list")?.Elements() ?? [])
        {
            if (resource.Attribute("dbid") is not null && Number(resource, "dbid") != dbId)
                return null;
            var owners = resource.Element("owner-list")?.Elements("owner").ToArray() ?? [];
            var waiters = resource.Element("waiter-list")?.Elements("waiter").ToArray() ?? [];
            if (owners.Length == 0 || waiters.Length == 0
                || owners.Concat(waiters).Any(x => Resolve(x) < 0))
                return null;
            string kind = Kinds.FirstOrDefault(x => x == resource.Name.LocalName) ?? "OTHER";
            string name = (string?)resource.Attribute("objectname") ?? "";
            string table = Tables.FirstOrDefault(t => name.EndsWith(".dbo." + t, StringComparison.OrdinalIgnoreCase))
                ?? "OTHER";
            long? hobt = long.TryParse((string?)resource.Attribute("hobtid"), out long h) && h > 0 ? h : null;
            var edges = (from owner in owners from waiter in waiters
                select new Rel75Edge(Resolve(owner), Resolve(waiter), Mode(owner), Mode(waiter))).ToArray();
            resources.Add(new(kind, table, hobt, edges));
        }
        if (resources.Count == 0) return null;
        var edgesAll = resources.SelectMany(x => x.Edges).Where(x => x.OwnerSpid != x.WaiterSpid).ToArray();
        bool Reaches(int start, int goal, HashSet<int> seen) =>
            start == goal || (seen.Add(start) && edgesAll.Where(x => x.WaiterSpid == start)
                .Any(x => Reaches(x.OwnerSpid, goal, seen)));
        bool cycle = edgesAll.Any(e => Reaches(e.OwnerSpid, e.WaiterSpid, []));
        return new(hostPid, dbId, spids.Values.Distinct().Order().ToArray(), victims.Distinct().Order().ToArray(),
            resources.ToArray(), cycle)
        {
            ObserverSpids = observerPid.HasValue
                ? processes.Where(p => Number(p, "hostpid") == observerPid)
                    .Select(p => Number(p, "spid")).Distinct().Order().ToArray()
                : null
        };
    }
}

internal sealed class Rel75DeadlockCapture : IAsyncDisposable
{
    private readonly SqlConnection db;
    private readonly string name;
    private bool created;
    internal int DatabaseId { get; private set; }

    internal Rel75DeadlockCapture(SqlConnection db, string nonce, string? scope = null)
    {
        this.db = db;
        if (nonce.Length != 32 || nonce.Any(c => !(c is >= 'a' and <= 'f' or >= '0' and <= '9')))
            throw new InvalidOperationException("REL75_INVALID_XE_NONCE");
        if (scope is not (null or "due_a" or "due_b"))
            throw new InvalidOperationException("REL75_INVALID_XE_SCOPE");
        name = "FmcgRel75_" + nonce + (scope is null ? "" : "_" + scope);
    }

    private static CommandDefinition Cmd(string sql, object? args = null) =>
        new(sql, args, commandTimeout: 5);

    internal async Task StartAsync(string nonce, string tenant)
    {
        await db.OpenAsync();
        if (tenant is not ("tenant-a" or "tenant-b")
            || !db.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase)
            || db.Database != $"Fmcg_App00_{nonce}_{(tenant == "tenant-a" ? "A" : "B")}"
            || await db.ExecuteScalarAsync<string>(Cmd("SELECT TOP(1) Nonce FROM dbo.App00ScratchMarker")) != nonce
            || await db.ExecuteScalarAsync<string>(Cmd("SELECT TenantId FROM dbo.AppTenantBinding WHERE Slot=1")) != tenant)
            throw new InvalidOperationException("REL75_INVALID_XE_TARGET");
        DatabaseId = await db.ExecuteScalarAsync<int>(Cmd("SELECT DB_ID()"));
        if (await db.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM sys.server_event_sessions WHERE name=@Name", new { Name = name })) != 0)
            throw new InvalidOperationException("REL75_XE_NAME_EXISTS");

        // Unique temporary in-memory session, only on this disposable hosted
        // LocalDB instance; no file target or alteration to a pre-existing XE session.
        await db.ExecuteAsync(Cmd($"CREATE EVENT SESSION [{name}] ON SERVER ADD EVENT sqlserver.xml_deadlock_report ADD TARGET package0.ring_buffer WITH (MAX_DISPATCH_LATENCY=1 SECONDS, STARTUP_STATE=OFF)"));
        created = true;
        await db.ExecuteAsync(Cmd($"ALTER EVENT SESSION [{name}] ON SERVER STATE=START"));
    }

    private sealed class XeBufferRow
    {
        public string? Xml { get; set; }
        public int DroppedEvents { get; set; }
        public int DroppedBuffers { get; set; }
        public int LargestDroppedEventSize { get; set; }
    }

    internal async Task<Rel75XeObservation> CaptureAsync(int[] hostPids, int? observerPid = null,
        int? otherOwnedDatabaseId = null)
    {
        // Give asynchronous XE dispatch its own bounded observation window;
        // this is AFTER the original outcome/deadline, never an extension of it.
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        var row = await db.QuerySingleOrDefaultAsync<XeBufferRow>(Cmd("""
            SELECT CAST(t.target_data AS nvarchar(max)) AS Xml,
                s.dropped_event_count AS DroppedEvents,
                s.dropped_buffer_count AS DroppedBuffers,
                s.largest_event_dropped_size AS LargestDroppedEventSize
            FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s
              ON t.event_session_address=s.address
            WHERE s.name=@Name AND t.target_name=N'ring_buffer'
            """, new { Name = name }));
        if (row?.Xml is not { } raw) throw new InvalidOperationException("REL75_XE_TARGET_UNAVAILABLE");
        return Rel75DeadlockWitness.ProjectBuffer(raw, DatabaseId, hostPids,
            row.DroppedEvents, row.DroppedBuffers, row.LargestDroppedEventSize, observerPid, otherOwnedDatabaseId);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (created) await db.ExecuteAsync(Cmd($"DROP EVENT SESSION [{name}] ON SERVER"));
        }
        finally { await db.DisposeAsync(); }
    }
}
