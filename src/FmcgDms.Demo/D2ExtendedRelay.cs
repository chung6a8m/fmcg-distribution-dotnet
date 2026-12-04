using System.Text.Json;

namespace FmcgDms.Demo;

// Bounded in-memory copy of existing redacted API/proxy stdout. No file
// writes during the observed request. Export once after host stop; an
// incomplete relay is evidence missing, never a manufactured terminal event.
internal sealed class D2ExtendedRelay(string root, string source, DemoRun run)
{
    private readonly List<JsonElement> rows = [];
    private readonly object gate = new();
    private int dropped;

    internal void Capture(string line)
    {
        const string api = "D2_PEER_HTTP ";
        const string proxy = "DEV_HTTP_PROXY ";
        try
        {
            bool isApi = line.StartsWith(api, StringComparison.Ordinal);
            if (!isApi && !line.StartsWith(proxy, StringComparison.Ordinal)) return;
            if (line.Length > 32768) { Interlocked.Increment(ref dropped); return; }
            using var doc = JsonDocument.Parse(line[(isApi ? api.Length : proxy.Length)..]);
            var row = doc.RootElement;
            if (row.GetProperty("schema").GetString() != (isApi ? "D2_PEER_API_V1" : "DEV_HTTP_PROXY_V1"))
                throw new InvalidDataException();
            string? route = row.GetProperty("route").GetString();
            if (route is not ("D2_POST" or "D2_TRIPS" or "C1_SESSION" or "C2_CONFIRM")) return;
            string? id = row.GetProperty("id").GetString();
            if (!Guid.TryParseExact(id, "N", out var parsed) || id != parsed.ToString("N"))
                throw new InvalidDataException();
            lock (gate)
            {
                if (rows.Count >= 4096) Interlocked.Increment(ref dropped);
                else rows.Add(row.Clone());
            }
        }
        catch { Interlocked.Increment(ref dropped); }
    }

    internal async Task Export()
    {
        string? directory = DevSqlObserver.EvidenceDirectory(root, run.Id, "app02d2", "D2-18-A", create: true);
        if (directory is null) throw new InvalidOperationException("D2 extended relay directory unavailable.");
        JsonElement[] records;
        lock (gate) records = rows.ToArray();
        string output = Path.Combine(directory, "f23209b-relay.json");
        await using var stream = File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await JsonSerializer.SerializeAsync(stream, new
        {
            schema = "F23209B_RELAY_V1", source, runId = run.Id,
            checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            dropped, records
        });
    }
}
