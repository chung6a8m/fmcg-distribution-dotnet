using System.Text.Json;

namespace FmcgDms.Demo;

internal static class DevSqlObserverProtocol
{
    // Fixed profile/scope and phase labels only: never accept arbitrary paths or business identifiers.
    internal static bool IsScope(string profile, string scope) =>
        (profile is "app03-5" or "app03-6") && scope == "resume"
        || profile == "app02d2" && scope is ("D2-07-A" or "D2-07-B" or "D2-13-A" or "D2-13-B" or "D2-14-A" or "D2-14-B"
            or "D2-15-A" or "D2-15-B" or "A-to-B" or "B-to-A" or "initial" or "setup"
            or "D2-08-A" or "D2-08-B" or "D2-12-A" or "D2-12-B"
            or "D2-18-A" or "D2-18-B")
        || (profile is "dev-f01" or "dev-f06" or "app02c3") && scope == "initial"
        || profile == "app02c4" && scope == "browser"
        || profile == "app02c3" && scope == "shipto";

    internal static bool IsD2RollbackPhase(string value) =>
        value is "rollback-stock-seed"
            or "rollback-stock-trigger-setup"
            or "rollback-stock-fault-post"
            or "rollback-stock-rollback-check"
            or "rollback-stock-trigger-drop"
            or "rollback-stock-replay"
            or "rollback-stock-posting-check"
            or "rollback-allocation-seed"
            or "rollback-allocation-trigger-setup"
            or "rollback-allocation-fault-post"
            or "rollback-allocation-rollback-check"
            or "rollback-allocation-trigger-drop"
            or "rollback-allocation-replay"
            or "rollback-allocation-posting-check";

    internal static bool IsD2Phase(string value) =>
        IsD2RollbackPhase(value) || value is "initial" or "origin-seed" or "peer-seed" or "peer-checks" or "seed"
            or "ack" or "restart-lookup" or "replay-checks" or "channel-off" or "channel-on"
            or "evidence-foreign-seed" or "evidence-prepare"
            or "evidence-cash-missing" or "evidence-cash-amount" or "evidence-cash-pending"
            or "evidence-cash-future" or "evidence-cash-self" or "evidence-cash-foreign"
            or "evidence-bank-missing" or "evidence-bank-pending" or "evidence-credit-missing"
            or "evidence-bank-binding" or "evidence-credit-origin" or "evidence-credit-reserve"
            or "evidence-credit-excess" or "evidence-credit-foreign" or "evidence-posting"
            or "evidence-cash-reuse" or "evidence-credit-reuse"
            or "f232-identity-seed" or "f232-identity-foreign-seed" or "f232-identity-cash"
            or "f232-identity-negative" or "f232-race-seed" or "f232-race-bank-inputs"
            or "f232-race-opening" or "f232-race-post" or "f232-race-arm-1" or "f232-race-arm-2"
            or "f232-race-reconcile"
            or "f232-old-seed" or "f232-old-ar" or "f232-old-custody"
            or "f232-old-balances" or "f232-new-sale" or "f232-old-reconcile";

    internal sealed record StartupProof(string Status, DateTimeOffset HandshakeUtc,
        DateTimeOffset ChildStartUtc, DateTimeOffset AvailableUtc,
        DateTimeOffset FirstSampleStartedUtc, DateTimeOffset FirstSampleUtc);

    internal sealed record StartupDecision(StartupProof? Proof, string Failure);
    internal sealed record HandshakeDecision(DateTimeOffset? SentUtc, string Failure);

    // Only a fixed short frame on a fresh, private, empty redirected stdin pipe.
    // No asynchronous write/flush is left pending during reap. The monotonic
    // admission fence still rejects a late OS write or a delayed parent continuation.
    internal static HandshakeDecision SendStart(TextWriter pipe, Func<bool> childExited,
        Func<TimeSpan> elapsed, TimeSpan budget, CancellationToken ct)
    {
        string Check()
        {
            ct.ThrowIfCancellationRequested();
            if (elapsed() >= budget) return "deadline";
            return childExited() ? "childExited" : "none";
        }

        string failure = Check();
        if (failure != "none") return new(null, failure);
        pipe.WriteLine("start");
        pipe.Flush();
        DateTimeOffset sent = DateTimeOffset.UtcNow;
        return new(sent, Check());
    }

    // Run the same proof/monotonic/cancellation checks off the ThreadPool. The
    // dedicated thread owns its bounded polling loop; await its completion before
    // disposing the Process. Delay never enqueues a timer continuation.
    internal static Task<StartupDecision> WaitForStartupDedicated(Func<StartupProof?> readProof,
        Func<bool> childExited, Func<TimeSpan> elapsed, TimeSpan budget, CancellationToken ct,
        Action<DateTimeOffset> started, Action<DateTimeOffset> completed)
        => Task.Factory.StartNew(() =>
        {
            started(DateTimeOffset.UtcNow);
            try
            {
                return WaitForStartup(readProof, childExited, elapsed, budget,
                    (delay, token) =>
                    {
                        token.WaitHandle.WaitOne(delay);
                        token.ThrowIfCancellationRequested();
                        return Task.CompletedTask;
                    }, ct).GetAwaiter().GetResult();
            }
            finally { completed(DateTimeOffset.UtcNow); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Read the first three flushed records from the owned child, not the async stdout marker.
    // Partial/malformed data is not proof. The caller fences admission with its monotonic deadline.
    internal static StartupProof? ReadStartup(string path, string source, string runId, string profile,
        string scope, string tenant, int pid, DateTimeOffset notBeforeUtc, DateTimeOffset observedUtc)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            using var first = JsonDocument.Parse(reader.ReadLine() ?? "");
            using var second = JsonDocument.Parse(reader.ReadLine() ?? "");
            using var third = JsonDocument.Parse(reader.ReadLine() ?? "");
            var row = first.RootElement;
            if (row.GetProperty("event").GetString() != "start" ||
                row.GetProperty("schema").GetString() != "DEV_SQL_OBSERVER_V1" ||
                row.GetProperty("source").GetString() != source || row.GetProperty("pid").GetInt32() != pid ||
                row.GetProperty("observerPid").GetInt32() != pid ||
                row.GetProperty("profile").GetString() != profile || row.GetProperty("scope").GetString() != scope ||
                row.GetProperty("runId").GetString() != runId || row.GetProperty("tenant").GetString() != tenant)
                return null;
            var available = second.RootElement;
            var sample = third.RootElement;
            if (available.GetProperty("event").GetString() != "available" ||
                available.GetProperty("sampleIntervalMs").GetInt32() != 250 ||
                available.GetProperty("commandTimeoutMs").GetInt32() != 1000 ||
                sample.GetProperty("finalSample").GetBoolean()) return null;

            var handshakeUtc = row.GetProperty("handshakeUtc").GetDateTimeOffset();
            var childStartUtc = row.GetProperty("utc").GetDateTimeOffset();
            var availableUtc = available.GetProperty("utc").GetDateTimeOffset();
            var sampleStartUtc = sample.GetProperty("startedUtc").GetDateTimeOffset();
            var sampleUtc = sample.GetProperty("utc").GetDateTimeOffset();
            if (handshakeUtc < notBeforeUtc || childStartUtc < handshakeUtc ||
                availableUtc < childStartUtc || sampleStartUtc < availableUtc ||
                sampleUtc < sampleStartUtc || sampleUtc > observedUtc) return null;

            string status;
            if (sample.GetProperty("event").GetString() == "sample" &&
                sample.GetProperty("rows").ValueKind == JsonValueKind.Array &&
                sample.GetProperty("rows").GetArrayLength() <= 32)
                status = sample.GetProperty("truncated").GetBoolean() ? "startedWithoutSample" : "ready";
            else if (sample.GetProperty("event").GetString() == "sampleUnavailable" &&
                sample.GetProperty("sqlNumber").GetInt32() == -2 &&
                sample.GetProperty("reason").GetString() == "commandTimeout")
                status = "startedWithoutSample";
            else return null;
            return new(status, handshakeUtc, childStartUtc, availableUtc, sampleStartUtc, sampleUtc);
        }
        catch { return null; }
    }

    // No stdout dependency and no late admission: read/validate, then recheck the
    // same monotonic budget, caller cancellation and child liveness before returning.
    // Polling only reads the evidence file; it does not retry a request or SQL operation.
    internal static async Task<StartupDecision> WaitForStartup(Func<StartupProof?> readProof,
        Func<bool> childExited, Func<TimeSpan> elapsed, TimeSpan budget,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var poll = TimeSpan.FromMilliseconds(25);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (elapsed() >= budget) return new(null, "deadline");
            if (childExited()) return new(null, "childExited");
            var proof = readProof();
            ct.ThrowIfCancellationRequested();
            var remaining = budget - elapsed();
            if (remaining <= TimeSpan.Zero) return new(null, "deadline");
            if (childExited()) return new(null, "childExited");
            if (proof is not null) return new(proof, "none");
            await delay(remaining < poll ? remaining : poll, ct);
        }
    }

    // Observer-only connection admission. The caller sets ConnectTimeout=2,
    // ConnectRetryCount=0 and Pooling=false and owns the same connection through
    // nonce/tenant checks and sampling. Open exceptions are not retried or hidden.
    internal static string OpenOnce(Action open, Func<bool> isOpen, Func<TimeSpan> elapsed,
        TimeSpan budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (elapsed() >= budget) return "deadline";
        open();
        ct.ThrowIfCancellationRequested();
        if (elapsed() >= budget) return "deadline";
        return isOpen() ? "opened" : "notOpen";
    }

    // Every wait has an explicit bound. Returning unconfirmed is never a claim of
    // termination; the parent must fence scratch cleanup in that disposition.
    internal static async Task<string> Reap(Action requestStop, Action closeJob, Action kill,
        Func<Task> waitForExit, TimeSpan graceful, TimeSpan forced)
    {
        try
        {
            requestStop();
            await waitForExit().WaitAsync(graceful);
            return "exited";
        }
        catch { }
        try
        {
            closeJob();
            await waitForExit().WaitAsync(forced);
            return "jobClosed";
        }
        catch { }
        try
        {
            kill();
            await waitForExit().WaitAsync(forced);
            return "killed";
        }
        catch { return "unconfirmed"; }
    }
}
