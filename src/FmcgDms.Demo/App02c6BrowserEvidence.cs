using System.Security.Cryptography;
using System.Text.Json;

namespace FmcgDms.Demo;

internal sealed record App02c6EvidenceFile(string File, string Sha256);
internal sealed record App02c6BrowserProof(JsonElement[] Assertions, Guid LostAckCommand, App02c6EvidenceFile[] Files);

/// <summary>Reads the harness-owned C.6 contract without traversing Playwright's private output.</summary>
internal static class App02c6BrowserEvidence
{
    internal static async Task<App02c6BrowserProof> Read(string browserDirectory, CancellationToken ct)
    {
        var assertions = new List<JsonElement>();
        var files = new List<App02c6EvidenceFile>();
        Guid lostAck = Guid.Empty;
        foreach (string slot in new[] { "A", "B", "peer" })
        {
            using var sql = await ReadFile($"{slot}-sql-assertions.json");
            RequireArray(sql.RootElement, "SQL assertions");
            foreach (var assertion in sql.RootElement.EnumerateArray())
            {
                string? actualSlot = Text(assertion, "slot");
                string? caseId = Text(assertion, "caseId");
                bool matchesScope = slot == "peer"
                    ? (actualSlot is "A" or "B") && (caseId is "DEV-01" or "DEV-06")
                    : actualSlot == slot && (caseId is "DEV-01" or "DEV-03" or "DEV-05" or "DEV-06" ||
                        slot == "A" && caseId == "DEV-11");
                if (!matchesScope || !assertion.TryGetProperty("expected", out _) ||
                    !assertion.TryGetProperty("actual", out _) || !assertion.TryGetProperty("diff", out var diff) ||
                    diff.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException($"C.6 {slot} SQL evidence has invalid scope or assertion shape.");
                assertions.Add(assertion.Clone());
            }

            using var http = await ReadFile($"{slot}-http-observations.json");
            RequireArray(http.RootElement, "HTTP observations");

            if (slot == "peer") continue;
            using var browser = await ReadFile($"{slot}-browser-evidence.json");
            if (Text(browser.RootElement, "slot") != slot ||
                !browser.RootElement.TryGetProperty("deliveryCommandId", out var command) ||
                command.ValueKind != JsonValueKind.String || !command.TryGetGuid(out Guid id) || id == Guid.Empty)
                throw new InvalidDataException($"C.6 {slot} browser evidence is not bound to its delivery command.");
            if (slot == "A") lostAck = id;
        }
        return new(assertions.ToArray(), lostAck, files.ToArray());

        async Task<JsonDocument> ReadFile(string name)
        {
            // A required-file read must fail when missing or inaccessible. Never search for a substitute.
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(browserDirectory, "evidence", name), ct);
            var document = JsonDocument.Parse(bytes);
            files.Add(new("evidence/" + name, Convert.ToHexString(SHA256.HashData(bytes))));
            return document;
        }
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static void RequireArray(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0 ||
            value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException($"C.6 {label} must be a nonempty array of objects.");
    }
}
