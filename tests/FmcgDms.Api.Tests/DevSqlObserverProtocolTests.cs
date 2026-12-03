using System.Text.Json;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class DevSqlObserverProtocolTests : IDisposable
{
    private readonly string file = Path.GetTempFileName();

    [Fact]
    public void Upgrade_scope_is_restricted_to_app03_field_and_settlement()
    {
        Assert.True(DevSqlObserverProtocol.IsScope("app03-5", "upgrade"));
        Assert.True(DevSqlObserverProtocol.IsScope("app03-6", "upgrade"));
        Assert.False(DevSqlObserverProtocol.IsScope("app03-4", "upgrade"));
        Assert.False(DevSqlObserverProtocol.IsScope("app02c4", "upgrade"));
        Assert.False(DevSqlObserverProtocol.IsScope("app03-5", "../upgrade"));
    }

    private static readonly DateTimeOffset Epoch = new(2026, 11, 28, 17, 0, 0, TimeSpan.Zero);

    private void WriteProof(string kind = "sample", bool truncated = false, string source = "source",
        string run = "run", string tenant = "tenant-a", int pid = 123, int sampleMs = 1500, bool final = false)
    {
        var first = new { @event = "start", schema = "DEV_SQL_OBSERVER_V1", source, pid, observerPid = pid,
            profile = "app03-6", scope = "resume", runId = run, tenant, handshakeUtc = Epoch.AddMilliseconds(10),
            utc = Epoch.AddMilliseconds(20) };
        var available = new { @event = "available", sampleIntervalMs = 250, commandTimeoutMs = 1000,
            utc = Epoch.AddMilliseconds(100) };
        var sample = new { @event = kind, truncated, rows = Array.Empty<object>(), finalSample = final,
            startedUtc = Epoch.AddMilliseconds(200), utc = Epoch.AddMilliseconds(sampleMs),
            sqlNumber = -2, reason = "commandTimeout" };
        File.WriteAllLines(file, new[] { JsonSerializer.Serialize(first), JsonSerializer.Serialize(available),
            JsonSerializer.Serialize(sample) });
    }

    private DevSqlObserverProtocol.StartupProof? Read(int observedMs = 2000) =>
        DevSqlObserverProtocol.ReadStartup(file, "source", "run", "app03-6", "resume", "tenant-a", 123,
            Epoch, Epoch.AddMilliseconds(observedMs));

    [Theory]
    [InlineData("sample", false, "ready")]
    [InlineData("sample", true, "startedWithoutSample")]
    [InlineData("sampleUnavailable", false, "startedWithoutSample")]
    [InlineData("unavailable", false, null)]
    public void Ready_requires_identity_and_actual_sample(string kind, bool truncated, string? expected)
    {
        WriteProof(kind, truncated);
        Assert.Equal(expected, Read()?.Status);
        Assert.Null(DevSqlObserverProtocol.ReadStartup(file, "source", "other", "app03-6", "resume", "tenant-a", 123, Epoch, Epoch.AddSeconds(2)));
        Assert.Null(DevSqlObserverProtocol.ReadStartup(file, "source", "run", "app03-6", "resume", "tenant-b", 123, Epoch, Epoch.AddSeconds(2)));
        Assert.Null(DevSqlObserverProtocol.ReadStartup(file, "source", "run", "app03-6", "resume", "tenant-a", 124, Epoch, Epoch.AddSeconds(2)));
    }

    [Fact]
    public void Missing_sample_never_ready()
    {
        WriteProof();
        File.WriteAllLines(file, File.ReadAllLines(file).Take(2).ToArray());
        Assert.Null(Read());
    }

    [Theory]
    [InlineData("source")]
    [InlineData("run")]
    [InlineData("tenant")]
    [InlineData("pid")]
    [InlineData("future")]
    [InlineData("final")]
    [InlineData("malformed")]
    [InlineData("profile")]
    [InlineData("handshake")]
    public void Invalid_proof_is_never_admitted(string defect)
    {
        WriteProof(source: defect == "source" ? "wrong" : "source", run: defect == "run" ? "wrong" : "run",
            tenant: defect == "tenant" ? "tenant-b" : "tenant-a", pid: defect == "pid" ? 456 : 123,
            sampleMs: defect == "future" ? 4001 : 1500, final: defect == "final");
        if (defect == "malformed") File.WriteAllLines(file, File.ReadAllLines(file).Take(2).Append("{").ToArray());
        if (defect == "profile") File.WriteAllText(file, File.ReadAllText(file).Replace("app03-6", "dev-f01"));
        Assert.Null(defect == "handshake"
            ? DevSqlObserverProtocol.ReadStartup(file, "source", "run", "app03-6", "resume", "tenant-a", 123,
                Epoch.AddMilliseconds(11), Epoch.AddSeconds(2))
            : Read());
    }

    [Fact]
    public async Task Flushed_sample_is_admitted_without_any_stdout_callback()
    {
        WriteProof();
        int ms = 0, polls = 0;
        var decision = await DevSqlObserverProtocol.WaitForStartup(
            () => { polls++; return ms >= 1500 ? Read(ms) : null; }, () => false,
            () => TimeSpan.FromMilliseconds(ms), TimeSpan.FromSeconds(4),
            (delay, _) => { ms += (int)delay.TotalMilliseconds; return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal("ready", decision.Proof?.Status);
        Assert.Equal("none", decision.Failure);
        Assert.True(polls > 1);
        Assert.InRange(ms, 1500, 3999);
    }

    [Theory]
    [InlineData("late-read")]
    [InlineData("late-poll")]
    [InlineData("already-exited")]
    [InlineData("exits-during-read")]
    [InlineData("never-ready")]
    public async Task Deadline_and_child_liveness_fence_admission(string mode)
    {
        WriteProof();
        int ms = mode == "late-poll" ? 4000 : 2000;
        bool exited = mode == "already-exited";
        var decision = await DevSqlObserverProtocol.WaitForStartup(() =>
        {
            if (mode == "late-read") ms = 4000;
            if (mode == "exits-during-read") exited = true;
            return mode == "never-ready" ? null : Read();
        }, () => exited, () => TimeSpan.FromMilliseconds(ms), TimeSpan.FromSeconds(4),
            (delay, _) => { ms += (int)delay.TotalMilliseconds; return Task.CompletedTask; }, CancellationToken.None);
        Assert.Null(decision.Proof);
        Assert.Equal(mode.Contains("exit", StringComparison.Ordinal) ? "childExited" : "deadline", decision.Failure);
    }

    [Fact]
    public async Task Cancellation_during_proof_read_cannot_admit()
    {
        WriteProof();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DevSqlObserverProtocol.WaitForStartup(
            () => { cancel.Cancel(); return Read(); }, () => false,
            () => TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            (_, _) => Task.CompletedTask, cancel.Token));
    }

    private sealed class HandshakeWriter(Action onWrite, Action onFlush) : StringWriter
    {
        public int Writes { get; private set; }
        public int Flushes { get; private set; }
        public override void WriteLine(string? value)
        {
            Writes++;
            onWrite();
            base.WriteLine(value);
        }
        public override void Flush()
        {
            Flushes++;
            onFlush();
            base.Flush();
        }
    }

    [Theory]
    [InlineData("ready", "none", 1)]
    [InlineData("late-before", "deadline", 0)]
    [InlineData("late-after", "deadline", 1)]
    [InlineData("exit-before", "childExited", 0)]
    [InlineData("exit-after", "childExited", 1)]
    public void Start_frame_is_sent_once_and_admitted_only_within_original_budget(
        string mode, string failure, int writes)
    {
        int ms = mode == "late-before" ? 4000 : 10;
        bool exited = mode == "exit-before";
        using var writer = new HandshakeWriter(() => { }, () =>
        {
            if (mode == "late-after") ms = 4000;
            if (mode == "exit-after") exited = true;
        });
        var result = DevSqlObserverProtocol.SendStart(writer, () => exited,
            () => TimeSpan.FromMilliseconds(ms), TimeSpan.FromSeconds(4), CancellationToken.None);
        Assert.Equal(failure, result.Failure);
        Assert.Equal(writes, writer.Writes);
        Assert.Equal(writes, writer.Flushes);
        Assert.Equal(writes == 1 ? "start" + writer.NewLine : "", writer.ToString());
        Assert.Equal(writes == 1, result.SentUtc.HasValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Start_frame_cancellation_is_not_admission(bool before)
    {
        using var cancel = new CancellationTokenSource();
        if (before) cancel.Cancel();
        using var writer = new HandshakeWriter(() => { }, () => cancel.Cancel());
        Assert.ThrowsAny<OperationCanceledException>(() => DevSqlObserverProtocol.SendStart(writer,
            () => false, () => TimeSpan.Zero, TimeSpan.FromSeconds(4), cancel.Token));
        Assert.Equal(before ? 0 : 1, writer.Writes);
    }

    [Fact]
    public void Failed_pipe_write_is_not_retried()
    {
        using var writer = new HandshakeWriter(() => throw new IOException(), () => { });
        Assert.Throws<IOException>(() => DevSqlObserverProtocol.SendStart(writer, () => false,
            () => TimeSpan.Zero, TimeSpan.FromSeconds(4), CancellationToken.None));
        Assert.Equal(1, writer.Writes);
        Assert.Equal(0, writer.Flushes);
    }

    [Fact]
    public async Task Dedicated_poll_runs_outside_thread_pool_and_preserves_proof_checks()
    {
        WriteProof();
        bool? poolThread = null;
        DateTimeOffset? started = null, completed = null;
        var decision = await DevSqlObserverProtocol.WaitForStartupDedicated(
            () => { poolThread = Thread.CurrentThread.IsThreadPoolThread; return Read(); },
            () => false, () => TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            CancellationToken.None, value => started = value, value => completed = value);
        Assert.Equal("ready", decision.Proof?.Status);
        Assert.Equal(false, poolThread);
        Assert.NotNull(started);
        Assert.NotNull(completed);
        Assert.True(started <= completed);
    }

    [Theory]
    [InlineData("ready", "opened", 1)]
    [InlineData("late-before", "deadline", 0)]
    [InlineData("late-after", "deadline", 1)]
    [InlineData("closed", "notOpen", 1)]
    public void Connection_is_opened_once_and_late_open_is_not_admitted(string mode, string expected, int attempts)
    {
        int calls = 0, ms = mode == "late-before" ? 2000 : 0;
        string actual = DevSqlObserverProtocol.OpenOnce(() =>
        {
            calls++;
            ms = mode == "late-after" ? 2000 : 1999;
        }, () => mode != "closed", () => TimeSpan.FromMilliseconds(ms),
            TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.Equal(expected, actual);
        Assert.Equal(attempts, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelled_connection_cannot_admit_or_retry(bool before)
    {
        using var cancel = new CancellationTokenSource();
        if (before) cancel.Cancel();
        int calls = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => DevSqlObserverProtocol.OpenOnce(
            () => { calls++; cancel.Cancel(); }, () => true, () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2), cancel.Token));
        Assert.Equal(before ? 0 : 1, calls);
    }

    [Fact]
    public void Failed_connection_is_not_retried()
    {
        int calls = 0;
        var failure = new TimeoutException();
        var actual = Assert.Throws<TimeoutException>(() => DevSqlObserverProtocol.OpenOnce(
            () => { calls++; throw failure; }, () => true, () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2), CancellationToken.None));
        Assert.Same(failure, actual);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(1, "exited", 1)]
    [InlineData(2, "jobClosed", 2)]
    [InlineData(3, "killed", 3)]
    [InlineData(4, "unconfirmed", 3)]
    public async Task Reap_bounds_all_waits(int exitsAt, string expected, int count)
    {
        int stage = 0;
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string actual = await DevSqlObserverProtocol.Reap(() => stage++, () => stage++, () => stage++,
            () => stage == exitsAt ? Task.CompletedTask : never.Task, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20));
        Assert.Equal(expected, actual);
        Assert.Equal(count, stage);
    }

    [Fact]
    public async Task Failed_stop_and_job_close_still_try_kill()
    {
        int killed = 0;
        string actual = await DevSqlObserverProtocol.Reap(() => throw new IOException(),
            () => throw new IOException(), () => killed++, () => Task.CompletedTask,
            TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20));
        Assert.Equal("killed", actual);
        Assert.Equal(1, killed);
    }

    [Theory]
    [InlineData("app03-5", "resume", true)]
    [InlineData("app03-6", "resume", true)]
    [InlineData("app02c3", "initial", true)]
    [InlineData("app02c3", "browser", false)]
    [InlineData("app02c3", "../initial", false)]
    [InlineData("app02c4", "browser", true)]
    [InlineData("app02c4", "initial", false)]
    [InlineData("app02c4", "../browser", false)]
    [InlineData("dev-f06", "browser", false)]
    [InlineData("dev-f01", "initial", true)]
    [InlineData("dev-f06", "initial", true)]
    [InlineData("app02d2", "initial", true)]
    [InlineData("app02d2", "D2-07-A", true)]
    [InlineData("app02d2", "D2-07-B", true)]
    [InlineData("app02d2", "D2-13-A", true)]
    [InlineData("app02d2", "D2-13-B", true)]
    [InlineData("app02d2", "D2-13-C", false)]
    [InlineData("dev-f01", "D2-13-A", false)]
    [InlineData("app02d2", "../D2-13-A", false)]
    [InlineData("app02d2", "D2-14-A", true)]
    [InlineData("app02d2", "D2-14-B", true)]
    [InlineData("app02d2", "D2-15-A", true)]
    [InlineData("app02d2", "D2-15-B", true)]
    [InlineData("app02d2", "A-to-B", true)]
    [InlineData("app02d2", "B-to-A", true)]
    [InlineData("dev-f01", "D2-07-A", false)]
    [InlineData("dev-f06", "resume", false)]
    [InlineData("app03-6", "initial", false)]
    [InlineData("app02d2", "D2-07-C", false)]
    [InlineData("app02d2", "../D2-07-A", false)]
    [InlineData("../dev-f01", "initial", false)]
    [InlineData("DEV-F01", "initial", false)]
    [InlineData("dev-f02", "initial", false)]
    public void Scope_is_strictly_profile_bound(string profile, string scope, bool expected)
        => Assert.Equal(expected, DevSqlObserverProtocol.IsScope(profile, scope));

    [Theory]
    [InlineData("initial", true)]
    [InlineData("origin-seed", true)]
    [InlineData("peer-seed", true)]
    [InlineData("peer-checks", true)]
    [InlineData("seed", true)]
    [InlineData("ack", true)]
    [InlineData("restart-lookup", true)]
    [InlineData("replay-checks", true)]
    [InlineData("channel-off", true)]
    [InlineData("channel-on", true)]
    [InlineData("evidence-foreign-seed", true)]
    [InlineData("evidence-prepare", true)]
    [InlineData("evidence-cash-missing", true)]
    [InlineData("evidence-cash-amount", true)]
    [InlineData("evidence-cash-pending", true)]
    [InlineData("evidence-cash-future", true)]
    [InlineData("evidence-cash-self", true)]
    [InlineData("evidence-cash-foreign", true)]
    [InlineData("evidence-bank-missing", true)]
    [InlineData("evidence-bank-pending", true)]
    [InlineData("evidence-credit-missing", true)]
    [InlineData("evidence-bank-binding", true)]
    [InlineData("evidence-credit-origin", true)]
    [InlineData("evidence-credit-reserve", true)]
    [InlineData("evidence-credit-excess", true)]
    [InlineData("evidence-credit-foreign", true)]
    [InlineData("evidence-posting", true)]
    [InlineData("evidence-cash-reuse", true)]
    [InlineData("evidence-credit-reuse", true)]
    [InlineData("rollback-stock-seed", true)]
    [InlineData("rollback-stock-trigger-setup", true)]
    [InlineData("rollback-stock-fault-post", true)]
    [InlineData("rollback-stock-rollback-check", true)]
    [InlineData("rollback-stock-trigger-drop", true)]
    [InlineData("rollback-stock-replay", true)]
    [InlineData("rollback-stock-posting-check", true)]
    [InlineData("rollback-allocation-seed", true)]
    [InlineData("rollback-allocation-trigger-setup", true)]
    [InlineData("rollback-allocation-fault-post", true)]
    [InlineData("rollback-allocation-rollback-check", true)]
    [InlineData("rollback-allocation-trigger-drop", true)]
    [InlineData("rollback-allocation-replay", true)]
    [InlineData("rollback-allocation-posting-check", true)]
    [InlineData("rollback-stock-unknown", false)]
    [InlineData("rollback-allocation/seed", false)]
    [InlineData("ROLLBACK-STOCK-SEED", false)]
    [InlineData("rollback-stock-../../seed", false)]
    [InlineData("../seed", false)]
    [InlineData("evidence-cash-unknown", false)]
    [InlineData("private-customer", false)]
    [InlineData("EVIDENCE-CASH-MISSING", false)]
    [InlineData("", false)]
    public void Phase_is_fixed_and_redacted(string phase, bool expected)
        => Assert.Equal(expected, DevSqlObserverProtocol.IsD2Phase(phase));

    public void Dispose() => File.Delete(file);
}
