using System.Text.Json;
using FmcgDms.Api.Persistence;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class D2PeerHttpTraceTests
{
    [Theory]
    [InlineData("POST", "/api/synthetic/app02d2/sales", "D2_POST")]
    [InlineData("POST", "/api/synthetic/app02c1/ship-to-selections", "C1_SHIP_TO")]
    [InlineData("POST", "/api/synthetic/app02c2/drafts", "C2_DRAFT")]
    [InlineData("POST", "/api/synthetic/app02c2/confirm", "C2_CONFIRM")]
    [InlineData("POST", "/api/synthetic/app02c2/reserve", "C2_RESERVE")]
    [InlineData("POST", "/api/synthetic/app02d1/quota", "D1_QUOTA")]
    [InlineData("POST", "/api/synthetic/app02d1/credit", "D1_CREDIT")]
    [InlineData("POST", "/api/synthetic/app02d1/load", "D1_LOAD")]
    [InlineData("POST", "/api/synthetic/app02c3/load", "C3_LOAD")]
    [InlineData("GET", "/api/synthetic/app02d2/sales/private-producer/private-command", "D2_LOOKUP")]
    [InlineData("GET", "/api/synthetic/app02c1/session", "C1_SESSION")]
    [InlineData("GET", "/api/synthetic/app02c2/session", "C2_SESSION")]
    [InlineData("GET", "/api/synthetic/app02d2/trips", "D2_TRIPS")]
    [InlineData("POST", "/api/synthetic/app02d2/trips", null)]
    [InlineData("GET", "/api/synthetic/app02d2/trips/11111111-1111-1111-1111-111111111111", null)]
    [InlineData("GET", "/api/synthetic/app02c4/trips", "C4_TRIPS")]
    [InlineData("GET", "/api/synthetic/app02c4/trips/11111111-1111-1111-1111-111111111111/lines", "C4_LINES")]
    [InlineData("GET", "/api/synthetic/app02c4/trips/11111111-1111-1111-1111-111111111111/ar", "C4_AR")]
    [InlineData("GET", "/api/synthetic/app02c4/trips/11111111-1111-1111-1111-111111111111/cases", "C4_CASES")]
    [InlineData("GET", "/api/synthetic/app02c4/trips/private/ar", null)]
    [InlineData("GET", "/api/synthetic/app02c4/trips/11111111-1111-1111-1111-111111111111/commands", null)]
    [InlineData("POST", "/api/synthetic/app02c4/trips", null)]
    [InlineData("POST", "/api/synthetic/app02c1/session", null)]
    [InlineData("GET", "/api/synthetic/app02d2/sales", null)]
    [InlineData("GET", "/api/synthetic/app02d2/sales/one/two/three", null)]
    [InlineData("POST", "/api/synthetic/app02d2/sales/one/two", null)]
    [InlineData("GET", "/health/live", null)]
    public void Route_is_a_fixed_label(string method, string path, string? expected)
        => Assert.Equal(expected, D2PeerHttpTrace.Route(method, path));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Observe_retains_response_or_original_exception_and_never_logs_identifiers(bool fault)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/synthetic/app02d2/sales/private-producer/private-command";
        ctx.Request.QueryString = new QueryString("?tripId=private-trip");
        ctx.Request.Headers.Authorization = "Bearer private-token";
        string id = Guid.NewGuid().ToString("N");
        ctx.Request.Headers[D2PeerHttpTrace.Header] = id;
        var rows = new List<string>();
        int called = 0;
        var original = new InvalidOperationException("private-message");
        Task Run() => D2PeerHttpTrace.Observe(ctx, () =>
        {
            called++;
            if (fault) throw original;
            ctx.Response.StatusCode = 404;
            return Task.CompletedTask;
        }, rows.Add);
        if (fault) Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(Run));
        else await Run();
        Assert.Equal(1, called);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.DoesNotContain("private-", row);
            using var json = JsonDocument.Parse(row["D2_PEER_HTTP ".Length..]);
            Assert.Equal(id, json.RootElement.GetProperty("id").GetString());
            Assert.Equal("D2_LOOKUP", json.RootElement.GetProperty("route").GetString());
        });
        using var end = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.Equal(fault, end.RootElement.GetProperty("faulted").GetBoolean());
        if (!fault) Assert.Equal(404, end.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Invalid_id_does_not_log_and_sink_failure_cannot_change_outcome()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/synthetic/app02d2/sales";
        ctx.Request.Headers[D2PeerHttpTrace.Header] = "private-id";
        int called = 0, logged = 0;
        await D2PeerHttpTrace.Observe(ctx, () => { called++; return Task.CompletedTask; }, _ => logged++);
        Assert.Equal(0, logged);
        ctx.Request.Headers[D2PeerHttpTrace.Header] = Guid.NewGuid().ToString("N");
        await D2PeerHttpTrace.Observe(ctx, () => { called++; return Task.CompletedTask; },
            _ => throw new IOException());
        Assert.Equal(2, called);

        // Reuse this existing test case so the Full CI .NET inventory stays
        // unchanged. Transaction phases belong only to the opted-in B Load.
        ctx.Request.Path = "/api/synthetic/app02d1/load";
        ctx.Request.Headers[D2PeerHttpTrace.SetupLoadHeader] = "1";
        var rows = new List<string>();
        await D2PeerHttpTrace.Observe(ctx, async () =>
        {
            D2PeerHttpTrace.MarkLoadTransaction("transaction_started");
            await Task.Yield();
            D2PeerHttpTrace.MarkLoadTransaction("commit_enter");
            D2PeerHttpTrace.MarkLoadTransaction("commit_returned");
            D2PeerHttpTrace.MarkLoadTransaction("private-stage");
        }, rows.Add);
        Assert.Equal(2, rows.Count);
        using var end = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.Equal(new[] { "transaction_started", "commit_enter", "commit_returned" },
            end.RootElement.GetProperty("loadTransaction").EnumerateArray()
                .Select(s => s.GetProperty("phase").GetString()).ToArray());
        Assert.DoesNotContain("private-stage", rows[1]);
        ctx.Request.Headers.Remove(D2PeerHttpTrace.SetupLoadHeader);
        rows.Clear();
        await D2PeerHttpTrace.Observe(ctx, () =>
        {
            D2PeerHttpTrace.MarkLoadTransaction("transaction_started");
            return Task.CompletedTask;
        }, rows.Add);
        using var ordinary = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.False(ordinary.RootElement.TryGetProperty("loadTransaction", out _));
    }
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task Sale_stage_witness_requires_opt_in_and_exact_header(bool enabled, bool marked, bool fault)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/synthetic/app02d2/sales";
        ctx.Request.Headers[D2PeerHttpTrace.Header] = Guid.NewGuid().ToString("N");
        if (marked) ctx.Request.Headers[D2PeerHttpTrace.SaleStageHeader] = "1";
        ctx.Request.Headers.Authorization = "Bearer private-token";
        var rows = new List<string>();
        var original = new InvalidOperationException("private-exception");
        async Task Next()
        {
            D2PeerHttpTrace.MarkSaleTransaction("transaction_started");
            await Task.Yield();
            D2PeerHttpTrace.MarkSaleTransaction("delivery_batch_enter");
            D2PeerHttpTrace.MarkSaleTransaction("private-stage");
            if (fault)
            {
                D2PeerHttpTrace.MarkSaleTransaction("fault", fault: original);
                D2PeerHttpTrace.MarkSaleTransaction("rollback_enter");
                D2PeerHttpTrace.MarkSaleTransaction("rollback_returned");
                throw original;
            }
            D2PeerHttpTrace.MarkSaleTransaction("delivery_batch_returned");
            D2PeerHttpTrace.MarkSaleTransaction("commit_enter");
            D2PeerHttpTrace.MarkSaleTransaction("commit_returned");
        }
        Task Run() => D2PeerHttpTrace.Observe(ctx, Next, rows.Add, enabled);
        if (fault) Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(Run));
        else await Run();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.DoesNotContain("private-", row));
        using var terminal = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.Equal(enabled && marked, terminal.RootElement.TryGetProperty("saleTransaction", out var tx));
        if (enabled && marked)
        {
            string[] expected = fault
                ? ["transaction_started", "delivery_batch_enter", "fault", "rollback_enter", "rollback_returned", "request_fault"]
                : ["transaction_started", "delivery_batch_enter", "delivery_batch_returned", "commit_enter", "commit_returned"];
            Assert.Equal(expected, tx.GetProperty("stages").EnumerateArray().Select(x => x.GetProperty("phase").GetString()).ToArray());
            Assert.False(tx.GetProperty("truncated").GetBoolean());
        }
    }

    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    public async Task Confirm_stage_witness_requires_opt_in_route_and_header(bool enabled, bool marked, bool confirmRoute, bool fault)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = confirmRoute ? "/api/synthetic/app02c2/confirm" : "/api/synthetic/app02d2/sales";
        ctx.Request.Headers[D2PeerHttpTrace.Header] = Guid.NewGuid().ToString("N");
        if (marked) ctx.Request.Headers[D2PeerHttpTrace.ConfirmStageHeader] = "1";
        ctx.Request.Headers.Authorization = "Bearer private-token";
        var rows = new List<string>();
        var original = new InvalidOperationException("private-exception");
        async Task Next()
        {
            D2PeerHttpTrace.MarkConfirmTransaction("transaction_started");
            await Task.Yield();
            D2PeerHttpTrace.MarkConfirmTransaction("order_batch_enter");
            D2PeerHttpTrace.MarkConfirmTransaction("private-stage");
            if (fault)
            {
                D2PeerHttpTrace.MarkConfirmTransaction("fault", fault: original);
                D2PeerHttpTrace.MarkConfirmTransaction("rollback_enter");
                D2PeerHttpTrace.MarkConfirmTransaction("rollback_returned");
                throw original;
            }
            D2PeerHttpTrace.MarkConfirmTransaction("order_batch_returned");
            D2PeerHttpTrace.MarkConfirmTransaction("commit_enter");
            D2PeerHttpTrace.MarkConfirmTransaction("commit_returned");
        }
        Task Run() => D2PeerHttpTrace.Observe(ctx, Next, rows.Add, confirmWitness: enabled);
        if (fault) Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(Run));
        else await Run();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.DoesNotContain("private-", row));
        using var terminal = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.Equal(enabled && marked && confirmRoute, terminal.RootElement.TryGetProperty("confirmTransaction", out var tx));
        if (enabled && marked && confirmRoute)
        {
            string[] expected = fault
                ? ["transaction_started", "order_batch_enter", "fault", "rollback_enter", "rollback_returned", "request_fault"]
                : ["transaction_started", "order_batch_enter", "order_batch_returned", "commit_enter", "commit_returned"];
            Assert.Equal(expected, tx.GetProperty("stages").EnumerateArray().Select(x => x.GetProperty("phase").GetString()).ToArray());
            Assert.False(tx.GetProperty("truncated").GetBoolean());
        }
    }


    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    public async Task ShipTo_stage_witness_requires_opt_in_route_and_header(bool enabled, bool marked, bool shipToRoute, bool fault)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = shipToRoute ? "/api/synthetic/app02c1/ship-to-selections" : "/api/synthetic/app02d2/sales";
        ctx.Request.Headers[D2PeerHttpTrace.Header] = Guid.NewGuid().ToString("N");
        if (marked) ctx.Request.Headers[D2PeerHttpTrace.ShipToStageHeader] = "1";
        ctx.Request.Headers.Authorization = "Bearer private-token";
        var rows = new List<string>();
        var command = Guid.NewGuid();
        var original = new InvalidOperationException("private-exception");
        async Task Next()
        {
            D2PeerHttpTrace.MarkShipToTransaction("transaction_started");
            D2PeerHttpTrace.BindShipToCommand(command, "tenant-a");
            await Task.Yield();
            D2PeerHttpTrace.MarkShipToTransaction("command_lookup_enter");
            D2PeerHttpTrace.MarkShipToTransaction("private-stage");
            if (fault) throw original;
            D2PeerHttpTrace.MarkShipToTransaction("command_lookup_returned");
            D2PeerHttpTrace.MarkShipToTransaction("commit_enter");
            D2PeerHttpTrace.MarkShipToTransaction("commit_returned");
        }
        Task Run() => D2PeerHttpTrace.Observe(ctx, Next, rows.Add, shipToWitness: enabled);
        if (fault) Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(Run));
        else await Run();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.DoesNotContain("private-", row));
        using var terminal = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.Equal(enabled && marked && shipToRoute, terminal.RootElement.TryGetProperty("shipToTransaction", out var tx));
        if (enabled && marked && shipToRoute)
        {
            Assert.Equal(command, tx.GetProperty("commandId").GetGuid());
            Assert.Equal("tenant-a", tx.GetProperty("tenant").GetString());
            string[] expected = fault
                ? ["transaction_started", "command_lookup_enter", "request_fault"]
                : ["transaction_started", "command_lookup_enter", "command_lookup_returned", "commit_enter", "commit_returned"];
            Assert.Equal(expected, tx.GetProperty("stages").EnumerateArray().Select(x => x.GetProperty("phase").GetString()).ToArray());
            Assert.False(tx.GetProperty("truncated").GetBoolean());
            var abort = tx.GetProperty("abortWitness");
            Assert.True(abort.GetProperty("registered").GetBoolean());
            Assert.False(abort.GetProperty("alreadyRequestedAtRegistration").GetBoolean());
            Assert.Equal(JsonValueKind.Null, abort.GetProperty("callback").ValueKind);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ShipTo_abort_callback_is_scoped_and_preserves_original_fault(bool enabled, bool preCancelled)
    {
        var ctx = new DefaultHttpContext();
        using var cancellation = new CancellationTokenSource();
        ctx.RequestAborted = cancellation.Token;
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/synthetic/app02c1/ship-to-selections";
        ctx.Request.Headers[D2PeerHttpTrace.Header] = Guid.NewGuid().ToString("N");
        ctx.Request.Headers[D2PeerHttpTrace.ShipToStageHeader] = "1";
        if (preCancelled) cancellation.Cancel();
        var rows = new List<string>();
        var original = new OperationCanceledException(cancellation.Token);
        async Task Next()
        {
            D2PeerHttpTrace.MarkShipToTransaction("command_lookup_enter");
            await Task.Run(() => cancellation.Cancel());
            D2PeerHttpTrace.MarkShipToTransaction("fault", fault: original);
            throw original;
        }
        Task Run() => D2PeerHttpTrace.Observe(ctx, Next, rows.Add, shipToWitness: enabled);
        Assert.Same(original, await Assert.ThrowsAsync<OperationCanceledException>(Run));
        Assert.Equal(2, rows.Count);
        using var terminal = JsonDocument.Parse(rows[1]["D2_PEER_HTTP ".Length..]);
        Assert.True(terminal.RootElement.GetProperty("requestAborted").GetBoolean());
        Assert.Equal(enabled, terminal.RootElement.TryGetProperty("shipToTransaction", out var tx));
        if (!enabled) return;
        var abort = tx.GetProperty("abortWitness");
        Assert.True(abort.GetProperty("registered").GetBoolean());
        Assert.Equal(preCancelled, abort.GetProperty("alreadyRequestedAtRegistration").GetBoolean());
        var callback = abort.GetProperty("callback");
        var fault = tx.GetProperty("stages").EnumerateArray().Single(r => r.GetProperty("phase").GetString() == "fault");
        Assert.True(callback.GetProperty("elapsedMs").GetDouble() <= fault.GetProperty("elapsedMs").GetDouble());
        Assert.True(callback.GetProperty("utc").TryGetDateTimeOffset(out _));
    }
}
