using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    private sealed record B01DRecovery(D2SaleInput Original, Guid SourceId, object Evidence);
    private sealed record B01DBrowserReceipt(D2SaleInput Original, BusinessCommandOutcome Posted,
        BusinessCommandOutcome Replayed, BusinessCommandOutcome LookedUp);

    // A real server and owned databases are required on both arms. The core
    // arm resets the actual TCP response; the browser arm runs the existing
    // Field workspace against Kestrel and independently drops its response.
    private async Task<B01DRecovery> CommitB01DAndRestart(SqlScratchFixture scratch, string cs, string peerCs,
        string clock, string tenant, D2SaleInput original, bool browser, CancellationToken token)
    {
        const string path = "/api/synthetic/app02d2/b01d/sales";
        string Lookup(D2SaleInput input) => "/api/synthetic/app02d2/sales/" + input.ProducerId + "/" +
            input.CommandId + "?tripId=" + input.TripId;
        Assert.True(OperatingSystem.IsWindows());
        Assert.Equal(@"(localdb)\MSSQLLocalDB", scratch.SqlServer, ignoreCase: true);
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var mainIdentity = await RecoveryDbIdentity(cs);
        var peerIdentity = await RecoveryDbIdentity(peerCs);
        var clockHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(clock, token)));
        string before = await B01DSaleDigest(cs);
        string peerBefore = await B01DSaleDigest(peerCs);
        App01e4ApiProcess? first = null;
        App01e4ApiProcess? resumed = null;
        try
        {
            first = await StartB01BProcess(scratch, key, token, b01d: true, browser: browser);
            var running = first.SnapshotState();
            string? transport = null;
            B01DBrowserReceipt? browserReceipt = null;
            using (var client = RecoveryClient(first.BaseAddress, tenant, SalesActor, "sales", key))
            {
                using var absent = await client.GetAsync(Lookup(original), token);
                Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
                if (browser)
                {
                    browserReceipt = await RunB01DBrowser(scratch, first.BaseAddress,
                        client.DefaultRequestHeaders.Authorization!.Parameter!, original, token);
                    var actual = browserReceipt.Original;
                    Assert.Equal(original, actual with { CommandId = original.CommandId, SourceNumber = original.SourceNumber });
                    Assert.NotEqual(original.CommandId, actual.CommandId);
                    original = actual;
                    Assert.Equal("APPLIED", browserReceipt.Posted.Status);
                    Assert.Equal(browserReceipt.Posted.SourceId, browserReceipt.Replayed.SourceId);
                    Assert.True(browserReceipt.Replayed.Replayed);
                    Assert.Equal(browserReceipt.Posted.SourceId, browserReceipt.LookedUp.SourceId);
                    Assert.True(browserReceipt.LookedUp.Replayed);
                }
                else
                {
                    await using var proxy = new App01e4TcpAckDrop();
                    using var lost = RecoveryClient(proxy.BaseAddress, tenant, SalesActor, "sales", key);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    Task<string> reset = proxy.DropOneAsync(first.Port, deadline.Token);
                    try
                    {
                        await Assert.ThrowsAsync<HttpRequestException>(async () =>
                        {
                            using var result = await lost.PostAsJsonAsync(path, original, deadline.Token);
                        });
                        transport = await reset;
                    }
                    finally
                    {
                        deadline.Cancel();
                        try { await reset; }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    }
                    Assert.StartsWith("HTTP/1.1 200", transport);
                }
            }
            string committed = await B01DSaleDigest(cs);
            Assert.NotEqual(before, committed);
            Guid source;
            using (var client = RecoveryClient(first.BaseAddress, tenant, SalesActor, "sales", key))
            {
                using var found = await client.GetAsync(Lookup(original), token);
                Assert.Equal(HttpStatusCode.OK, found.StatusCode);
                var result = (await found.Content.ReadFromJsonAsync<BusinessCommandOutcome>(token))!;
                source = Applied(result);
                Assert.True(result.Replayed);
                if (browserReceipt is not null) Assert.Equal(source, browserReceipt.Posted.SourceId);
            }
            await first.DisposeAsync();
            var stopped = first.SnapshotState();
            Assert.True(stopped.Exited);
            Assert.NotNull(stopped.StoppedUtc);
            first = null;
            string stoppedDigest = await B01DSaleDigest(cs);
            Assert.Equal(committed, stoppedDigest);
            resumed = await StartB01BProcess(scratch, key, token, b01d: true, browser: browser);
            var newProcess = resumed.SnapshotState();
            Assert.NotEqual(stopped.Pid, newProcess.Pid);
            Assert.True(newProcess.StartedUtc >= stopped.StoppedUtc!.Value);
            Assert.Equal(mainIdentity, await RecoveryDbIdentity(cs));
            Assert.Equal(peerIdentity, await RecoveryDbIdentity(peerCs));
            Assert.Equal(clockHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(clock, token))));
            string resumedDigest = await B01DSaleDigest(cs);
            Assert.Equal(committed, resumedDigest);

            using var restored = RecoveryClient(resumed.BaseAddress, tenant, SalesActor, "sales", key);
            using var lookup = await restored.GetAsync(Lookup(original), token);
            Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
            var recovered = (await lookup.Content.ReadFromJsonAsync<BusinessCommandOutcome>(token))!;
            Assert.Equal(source, recovered.SourceId);
            Assert.True(recovered.Replayed);
            using var replay = await restored.PostAsJsonAsync(path, original, token);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayed = (await replay.Content.ReadFromJsonAsync<BusinessCommandOutcome>(token))!;
            Assert.Equal(source, replayed.SourceId);
            Assert.True(replayed.Replayed);
            using var changed = await restored.PostAsJsonAsync(path, original with { ReceivedCashAmount = 39999 }, token);
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            Assert.Equal(committed, await B01DSaleDigest(cs));
            string peerAfter = await B01DSaleDigest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            return new(original, source, new { stage = "lost-ack-os-restart", browser, transport, browserReceipt,
                original, source, running, stopped, newProcess, mainIdentity, peerIdentity, clockHash,
                before, committed, stoppedDigest, resumedDigest, peerBefore, peerAfter, recovered, replayed });
        }
        finally
        {
            if (first is not null) await first.DisposeAsync();
            if (resumed is not null) await resumed.DisposeAsync();
        }
    }

    // Include every financial and issue row, command scope and immutable
    // pricing snapshot in the before/stop/resume/replay comparison.
    private async Task<string> B01DSaleDigest(string cs)
    {
        await using var db = new SqlConnection(cs);
        List<string> rows = [await RecoveryDigest(cs)];
        foreach (string table in new[] { "D2SaleCommandScope", "App03BSalePricing", "CashReceipt",
            "ReceiptAllocation", "DeliveryStockIssue", "VerifiedCashEvidence", "BLocalSalePayment" })
        {
            string key = await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT STRING_AGG(QUOTENAME(c.name),',') WITHIN GROUP(ORDER BY ic.key_ordinal)
                FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.object_id=OBJECT_ID(@Name) AND i.is_primary_key=1 AND ic.key_ordinal>0;
                """, new { Name = "dbo." + table }, cancellationToken: ct));
            Assert.False(string.IsNullOrWhiteSpace(key));
            string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition(
                $"SELECT * FROM dbo.[{table}] ORDER BY {key} FOR JSON PATH, INCLUDE_NULL_VALUES", cancellationToken: ct)));
            rows.Add(table + ":" + json);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows))));
    }

    private static async Task<B01DBrowserReceipt> RunB01DBrowser(SqlScratchFixture scratch, Uri address,
        string token, D2SaleInput expected, CancellationToken ct)
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "FmcgDms.slnx")))
            root = Directory.GetParent(root)?.FullName;
        if (root is null) throw new InvalidOperationException("Cannot locate solution root.");
        string web = Path.Combine(root, "web");
        string cli = Path.Combine(web, "node_modules", "@playwright", "test", "cli.js");
        if (!File.Exists(cli)) throw new FileNotFoundException("B01D requires installed Playwright.");
        string output = Path.Combine(web, "test-results", "b01d", scratch.Nonce);
        if (Directory.Exists(output)) throw new InvalidOperationException("B01D browser evidence already exists.");
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = web, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(cli);
        start.ArgumentList.Add("test");
        start.ArgumentList.Add("--config=playwright.b01d.config.ts");
        start.Environment["B01D_WEB_URL"] = address.ToString().TrimEnd('/');
        start.Environment["B01D_RUN_ID"] = scratch.Nonce;
        start.Environment["B01D_SALES_TOKEN"] = token;
        start.Environment["B01D_TRIP_ID"] = expected.TripId.ToString("D");
        start.Environment["B01D_CUSTOMER_ID"] = expected.CustomerId.ToString("D");
        start.Environment["B01D_MANIFEST_ID"] = expected.TripManifestLineId.ToString("D");
        start.Environment["B01D_SELECTION_ID"] = expected.SelectionId.ToString("D");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Chromium harness.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            // Never echo raw child output: the signed token stays in process
            // environment and browser evidence has traces/screenshots disabled.
            await Task.WhenAll(stdout, stderr);
        }
        Assert.Equal(0, process.ExitCode);
        string receipt = Path.Combine(output, "receipt.json");
        Assert.True(File.Exists(receipt), "B01D browser receipt missing.");
        return JsonSerializer.Deserialize<B01DBrowserReceipt>(await File.ReadAllTextAsync(receipt, ct),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
