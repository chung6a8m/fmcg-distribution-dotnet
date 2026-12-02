using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App02c6BrowserEvidenceTests : IDisposable
{
    private static readonly Guid OriginalACommand = new("c095bf10-e318-4f64-96be-20a1c37397ad");
    private static readonly Guid OriginalBCommand = new("5f73c264-a2ee-4c64-9df5-048d175eea2f");
    private static readonly string[] RequiredFiles =
    [
        "A-sql-assertions.json", "B-sql-assertions.json", "peer-sql-assertions.json",
        "A-http-observations.json", "B-http-observations.json", "peer-http-observations.json",
        "A-browser-evidence.json", "B-browser-evidence.json"
    ];
    private readonly string directory = Directory.CreateTempSubdirectory("app02c6-browser-evidence-").FullName;
    private string BrowserDirectory => Path.Combine(directory, "current-run");

    [Fact]
    public async Task Reads_owned_evidence_preserves_A_recovery_identity_and_hashes_exact_bytes()
    {
        var expectedBytes = WriteValidEvidence();

        var result = await App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken);

        Assert.Equal(OriginalACommand, result.LostAckCommand);
        Assert.Equal(13, result.Assertions.Length);
        Assert.Equal(
            new[] { "A:DEV-01", "A:DEV-01", "A:DEV-03", "A:DEV-05", "A:DEV-06", "A:DEV-06", "A:DEV-11",
                "B:DEV-01", "B:DEV-01", "B:DEV-03", "B:DEV-05", "B:DEV-06", "B:DEV-06" },
            result.Assertions.Select(row => row.GetProperty("slot").GetString() + ":" + row.GetProperty("caseId").GetString())
                .Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(RequiredFiles.Select(name => "evidence/" + name).Order(StringComparer.Ordinal).ToArray(),
            result.Files.Select(file => file.File).Order(StringComparer.Ordinal).ToArray());
        Assert.All(result.Files, file => Assert.Equal(
            Convert.ToHexString(SHA256.HashData(expectedBytes[file.File])), file.Sha256));
    }

    [Fact]
    public async Task Preserves_failed_SQL_assertions_for_the_existing_acceptance_gate()
    {
        WriteValidEvidence();
        WriteJson("A-sql-assertions.json", new[] { new
        {
            slot = "A", caseId = "DEV-01", phase = "readback",
            expected = new { main = 40 }, actual = new { main = 39 },
            diff = new[] { new { field = "main", expected = 40, actual = 39 } }
        } });

        var result = await App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken);

        var failed = Assert.Single(result.Assertions.Where(row => row.GetProperty("diff").GetArrayLength() != 0));
        Assert.Equal("A", failed.GetProperty("slot").GetString());
        Assert.Equal("DEV-01", failed.GetProperty("caseId").GetString());
        Assert.Equal(40, failed.GetProperty("expected").GetProperty("main").GetInt32());
        Assert.Equal(39, failed.GetProperty("actual").GetProperty("main").GetInt32());
        var difference = Assert.Single(failed.GetProperty("diff").EnumerateArray());
        Assert.Equal("main", difference.GetProperty("field").GetString());
        Assert.Equal(39, difference.GetProperty("actual").GetInt32());
    }

    [Fact]
    public async Task Does_not_open_Playwright_private_tree_or_shadow_and_sibling_evidence()
    {
        WriteValidEvidence();
        string privateDirectory = Path.Combine(BrowserDirectory, "browser", ".playwright-artifacts-0");
        Directory.CreateDirectory(privateDirectory);
        string privateFile = Path.Combine(privateDirectory, "sql-assertions.json");
        File.WriteAllText(privateFile, "unowned, malformed Playwright output");
        using var inaccessible = new FileStream(privateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        WriteOutsideEvidence(Path.Combine(BrowserDirectory, "browser", "old-attempt"));
        WriteOutsideEvidence(Path.Combine(directory, "sibling-run", "evidence"));
        File.WriteAllText(Path.Combine(BrowserDirectory, "A-browser-evidence.json"), "not owned evidence");

        var result = await App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken);

        Assert.Equal(OriginalACommand, result.LostAckCommand);
        Assert.Equal(13, result.Assertions.Length);
        Assert.Equal(8, result.Files.Length);
        Assert.DoesNotContain(result.Files, file => file.File.Contains("browser/", StringComparison.Ordinal)
            || file.File.Contains("sibling", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("A-sql-assertions.json")]
    [InlineData("B-sql-assertions.json")]
    [InlineData("peer-sql-assertions.json")]
    [InlineData("A-http-observations.json")]
    [InlineData("B-http-observations.json")]
    [InlineData("peer-http-observations.json")]
    [InlineData("A-browser-evidence.json")]
    [InlineData("B-browser-evidence.json")]
    public async Task Every_owned_file_is_required_even_when_shadows_have_the_same_name(string name)
    {
        var bytes = WriteValidEvidence()["evidence/" + name];
        File.Delete(EvidencePath(name));
        foreach (string shadow in new[] { Path.Combine(BrowserDirectory, "browser", "shadow"),
            Path.Combine(directory, "sibling-run", "evidence") })
        {
            Directory.CreateDirectory(shadow);
            File.WriteAllBytes(Path.Combine(shadow, name), bytes);
        }

        Assert.NotNull(await Record.ExceptionAsync(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData("A-sql-assertions.json", "[")]
    [InlineData("A-sql-assertions.json", "{}")]
    [InlineData("A-sql-assertions.json", "[]")]
    [InlineData("B-sql-assertions.json", "[]")]
    [InlineData("peer-sql-assertions.json", "[]")]
    [InlineData("A-sql-assertions.json", "[null]")]
    [InlineData("A-sql-assertions.json", "[42]")]
    [InlineData("A-sql-assertions.json", "[{}]")]
    [InlineData("A-sql-assertions.json", "[{\"slot\":\"A\",\"caseId\":\"DEV-01\",\"actual\":{},\"diff\":[]}]")]
    [InlineData("A-sql-assertions.json", "[{\"slot\":\"A\",\"caseId\":\"DEV-01\",\"expected\":{},\"diff\":[]}]")]
    [InlineData("A-sql-assertions.json", "[{\"slot\":\"A\",\"caseId\":\"DEV-01\",\"expected\":{},\"actual\":{}}]")]
    [InlineData("A-sql-assertions.json", "[{\"slot\":\"A\",\"caseId\":\"DEV-01\",\"expected\":{},\"actual\":{},\"diff\":{}}]")]
    [InlineData("A-sql-assertions.json", "[{\"slot\":\"A\",\"caseId\":\"DEV-01\",\"expected\":{},\"actual\":{},\"diff\":null}]")]
    [InlineData("A-http-observations.json", "[")]
    [InlineData("A-http-observations.json", "{}")]
    [InlineData("A-http-observations.json", "[]")]
    [InlineData("B-http-observations.json", "[]")]
    [InlineData("peer-http-observations.json", "[]")]
    [InlineData("A-http-observations.json", "[null]")]
    [InlineData("A-browser-evidence.json", "{")]
    [InlineData("A-browser-evidence.json", "[]")]
    [InlineData("B-browser-evidence.json", "null")]
    public async Task Rejects_malformed_empty_or_wrong_shape_owned_evidence(string name, string contents)
    {
        WriteValidEvidence();
        File.WriteAllText(EvidencePath(name), contents);

        Assert.NotNull(await Record.ExceptionAsync(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData("A", "B", "DEV-01")]
    [InlineData("B", "A", "DEV-01")]
    [InlineData("A", "a", "DEV-01")]
    [InlineData("A", "", "DEV-01")]
    [InlineData("A", "A", "DEV-02")]
    [InlineData("A", "A", "DEV-99")]
    [InlineData("A", "A", "dev-01")]
    [InlineData("B", "B", "DEV-11")]
    [InlineData("peer", "C", "DEV-01")]
    [InlineData("peer", "A", "DEV-03")]
    [InlineData("peer", "B", "DEV-11")]
    public async Task Rejects_assertions_bound_to_another_slot_or_unowned_case(string fileSlot, string rowSlot, string caseId)
    {
        WriteValidEvidence();
        WriteJson(fileSlot + "-sql-assertions.json", new[] { Assertion(rowSlot, caseId) });

        Assert.NotNull(await Record.ExceptionAsync(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData("A", "{}")]
    [InlineData("A", "{\"slot\":\"B\",\"deliveryCommandId\":\"c095bf10-e318-4f64-96be-20a1c37397ad\"}")]
    [InlineData("B", "{\"slot\":\"A\",\"deliveryCommandId\":\"5f73c264-a2ee-4c64-9df5-048d175eea2f\"}")]
    [InlineData("A", "{\"slot\":\"A\",\"deliveryCommandId\":\"00000000-0000-0000-0000-000000000000\"}")]
    [InlineData("B", "{\"slot\":\"B\",\"deliveryCommandId\":\"not-a-guid\"}")]
    [InlineData("A", "{\"slot\":\"A\",\"deliveryCommandId\":null}")]
    public async Task Rejects_missing_misbound_or_empty_delivery_recovery_identity(string slot, string contents)
    {
        WriteValidEvidence();
        File.WriteAllText(EvidencePath(slot + "-browser-evidence.json"), contents);

        Assert.NotNull(await Record.ExceptionAsync(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_unreadable_owned_file_is_not_skipped()
    {
        WriteValidEvidence();
        using var inaccessible = new FileStream(EvidencePath("B-http-observations.json"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await Assert.ThrowsAnyAsync<IOException>(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_does_not_return_partial_evidence()
    {
        WriteValidEvidence();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            App02c6BrowserEvidence.Read(BrowserDirectory, cancellation.Token));
    }

    private Dictionary<string, byte[]> WriteValidEvidence()
    {
        Directory.CreateDirectory(Path.Combine(BrowserDirectory, "evidence"));
        WriteJson("A-sql-assertions.json", new[] { "DEV-01", "DEV-03", "DEV-05", "DEV-06", "DEV-11" }
            .Select(caseId => Assertion("A", caseId)).ToArray());
        WriteJson("B-sql-assertions.json", new[] { "DEV-01", "DEV-03", "DEV-05", "DEV-06" }
            .Select(caseId => Assertion("B", caseId)).ToArray());
        WriteJson("peer-sql-assertions.json", new[] { Assertion("A", "DEV-01"), Assertion("A", "DEV-06"),
            Assertion("B", "DEV-01"), Assertion("B", "DEV-06") });
        foreach (string slot in new[] { "A", "B", "peer" })
            File.WriteAllText(EvidencePath(slot + "-http-observations.json"),
                "[\n  { \"path\": \"3/load\", \"operation\": \"Nạp hàng\", \"status\": 200 }\n]\n", new UTF8Encoding(false));
        WriteJson("A-browser-evidence.json", new { slot = "A", deliveryCommandId = OriginalACommand });
        WriteJson("B-browser-evidence.json", new { slot = "B", deliveryCommandId = OriginalBCommand });
        return RequiredFiles.ToDictionary(name => "evidence/" + name, name => File.ReadAllBytes(EvidencePath(name)),
            StringComparer.Ordinal);
    }

    private static object Assertion(string slot, string caseId) => new
    {
        slot, caseId, phase = "readback", expected = new { main = 40 }, actual = new { main = 40 }, diff = Array.Empty<object>()
    };

    private static void WriteOutsideEvidence(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "sql-assertions.json"), "unowned assertions must never be parsed");
        File.WriteAllText(Path.Combine(path, "A-sql-assertions.json"), "unowned assertions must never be parsed");
        const string wrongIdentity = "{\"slot\":\"A\",\"deliveryCommandId\":\"28901b2f-c7e0-46fa-8618-12bfc7799c39\"}";
        File.WriteAllText(Path.Combine(path, "browser-evidence.json"), wrongIdentity);
        File.WriteAllText(Path.Combine(path, "A-browser-evidence.json"), wrongIdentity);
    }

    private string EvidencePath(string name) => Path.Combine(BrowserDirectory, "evidence", name);
    private void WriteJson(string name, object value) => File.WriteAllText(EvidencePath(name), JsonSerializer.Serialize(value),
        new UTF8Encoding(false));
    public void Dispose() => Directory.Delete(directory, recursive: true);
}
