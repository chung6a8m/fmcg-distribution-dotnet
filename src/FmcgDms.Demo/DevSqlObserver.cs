using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// One managed child per tenant. A child cannot open a database until its parent
// attaches the kill-on-close job and sends the start handshake. No arbitrary
// server, database, query, destination or secrets are accepted by the child.
internal sealed partial class DevSqlObserver : IAsyncDisposable
{
    private const string Marker = "DEV_SQL_OBSERVER_V1 ";
    private static readonly ConcurrentDictionary<string, byte> UnsafeRuns = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Stages = ["entered", "guarded", "handshake", "file-open",
        "connection-open", "ownership-verified", "visibility-verified", "sample-loop", "ready", "startedWithoutSample"];
    private readonly Process child;
    private readonly App03ChildJob job;
    private readonly string directory, runId, source, profile, scope, tenant, receipt;
    private readonly object gate = new();
    private readonly List<string> observed = [];
    private readonly List<(string Stage, DateTimeOffset ReceivedUtc)> stageReceipts = [];
    private bool stderrObserved, disposed;
    private int? exitCode;
    private string cleanup = "notStarted";

    private DevSqlObserver(Process child, App03ChildJob job, string directory, string source,
        string runId, string profile, string scope, string tenant, string receipt)
    {
        this.child = child; this.job = job; this.directory = directory; this.source = source;
        this.runId = runId; this.profile = profile; this.scope = scope; this.tenant = tenant; this.receipt = receipt;
    }

    internal static bool Hosted => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows";

    internal static void RequireCleanupSafe(string runId)
    {
        if (UnsafeRuns.ContainsKey(runId))
            throw new InvalidOperationException("Diagnostic child exit unconfirmed; retain owned scratch for safe cleanup.");
    }

    internal static string? EvidenceDirectory(string root, string runId, string profile, string scope, bool create = false)
    {
        if (!Hosted || !DevSqlObserverProtocol.IsScope(profile, scope)) return null;
        try
        {
            _ = new DemoRun(runId);
            string full = Path.GetFullPath(root);
            string assembly = typeof(DevSqlObserver).Assembly.Location;
            string expected = Path.Combine(full, "src", "FmcgDms.Demo", "bin", "Release", "net10.0", "FmcgDms.Demo.dll");
            if (!string.Equals(assembly, expected, StringComparison.OrdinalIgnoreCase)) return null;
            foreach (string part in new[] { "TestResults", profile, runId })
            {
                full = Path.Combine(full, part);
                if (create && !Directory.Exists(full)) Directory.CreateDirectory(full);
                if (!Directory.Exists(full) || File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) return null;
            }
            return full;
        }
        catch { return null; }
    }

    private static (string Sample, string Receipt) Names(string profile, string scope, string tenant)
    {
        if (scope == "resume")
        {
            if (profile == "app03-6" && tenant == "tenant-a")
                return ("sql-reads.ndjson", "sql-catalog-observer.json");
            string suffix = tenant == "tenant-a" ? "a" : "b";
            return ($"sql-resume-{suffix}.ndjson", $"sql-resume-{suffix}-observer.json");
        }
        return ($"d2-peer-{scope}-{tenant}-sql.ndjson", $"d2-peer-{scope}-{tenant}-observer.json");
    }

    internal static async Task<DevSqlObserver?> Start(string root, string source, string runId,
        string profile, string scope, string tenant, CancellationToken ct)
    {
        string? directory = EvidenceDirectory(root, runId, profile, scope);
        if (directory is null || tenant is not ("tenant-a" or "tenant-b")) return null;
        var names = Names(profile, scope, tenant);
        if (File.Exists(Path.Combine(directory, names.Sample)) || File.Exists(Path.Combine(directory, names.Receipt))) return null;
        var startedUtc = DateTimeOffset.UtcNow;
        long stamp = Stopwatch.GetTimestamp();
        Process? process = null;
        App03ChildJob? job = null;
        DevSqlObserver? observer = null;
        string status = "unavailable", failure = "none";
        int? pid = null;
        TimeSpan startupBudget = TimeSpan.FromSeconds(scope == "resume" ? 8 : 4);
        long? startupStamp = null;
        DateTimeOffset? jobAttachedUtc = null, handshakeStartedUtc = null, handshakeSentUtc = null,
            startupPollStartedUtc = null, startupPollCompletedUtc = null, startupDecisionUtc = null;
        double? handshakeElapsedMs = null, startupElapsedMs = null;
        DevSqlObserverProtocol.StartupProof? startupProof = null;
        try
        {
            string dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidOperationException();
            var info = new ProcessStartInfo(Path.Combine(dotnetRoot, "dotnet.exe"))
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { typeof(DevSqlObserver).Assembly.Location, "DevSqlObserver",
                root, source, runId, profile, scope, tenant })
                info.ArgumentList.Add(arg);
            DevSqlObserverEnvironment.Configure(info, Environment.GetEnvironmentVariable,
                OperatingSystem.IsWindows(), profile, scope);
            job = new App03ChildJob();
            process = Process.Start(info) ?? throw new InvalidOperationException();
            pid = process.Id;
            job.Attach(process);
            jobAttachedUtc = DateTimeOffset.UtcNow;
            observer = new(process, job, directory, source, runId, profile, scope, tenant, names.Receipt);
            process.OutputDataReceived += (_, e) => observer.OnOutput(e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) lock (observer.gate) observer.stderrObserved = true;
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            long budgetStart = Stopwatch.GetTimestamp();
            startupStamp = budgetStart;
            DateTimeOffset handshakeStart = DateTimeOffset.UtcNow;
            handshakeStartedUtc = handshakeStart;
            startup.CancelAfter(startupBudget);
            // The pipe is private, newly created, empty, and carries only one short start frame.
            // Send synchronously after the job attach; do not queue async write/flush continuations.
            var handshake = DevSqlObserverProtocol.SendStart(process.StandardInput, () => process.HasExited,
                () => Stopwatch.GetElapsedTime(budgetStart), startupBudget, startup.Token);
            handshakeSentUtc = handshake.SentUtc;
            handshakeElapsedMs = Stopwatch.GetElapsedTime(budgetStart).TotalMilliseconds;
            var decision = handshake.Failure == "none"
                ? await DevSqlObserverProtocol.WaitForStartupDedicated(
                    () => DevSqlObserverProtocol.ReadStartup(Path.Combine(directory, names.Sample), source,
                        runId, profile, scope, tenant, process.Id, handshakeStart, DateTimeOffset.UtcNow),
                    () => process.HasExited, () => Stopwatch.GetElapsedTime(budgetStart), startupBudget,
                    startup.Token, time => startupPollStartedUtc = time, time => startupPollCompletedUtc = time)
                : new DevSqlObserverProtocol.StartupDecision(null, handshake.Failure);
            // Recheck at the actual parent admission boundary. Never promote after timeout/cleanup.
            startup.Token.ThrowIfCancellationRequested();
            bool exited = process.HasExited;
            startupDecisionUtc = DateTimeOffset.UtcNow;
            startupElapsedMs = Stopwatch.GetElapsedTime(budgetStart).TotalMilliseconds;
            if (startupElapsedMs.Value >= startupBudget.TotalMilliseconds || decision.Failure == "deadline")
            {
                status = "startupTimeout";
                failure = "deadline";
            }
            else if (exited || decision.Failure == "childExited") failure = "childExited";
            else if (decision.Proof is { } proof)
            {
                startupProof = proof;
                status = proof.Status;
                return observer;
            }
            else failure = "missingStartupProof";
        }
        catch (OperationCanceledException)
        {
            status = ct.IsCancellationRequested ? "callerCancelled" : "startupTimeout";
            failure = ct.IsCancellationRequested ? "callerCancelled" : "deadline";
        }
        catch (Exception ex)
        {
            failure = ex switch
            {
                System.ComponentModel.Win32Exception => "nativeProcess",
                IOException => "io",
                UnauthorizedAccessException => "access",
                _ => "other"
            };
        }
        finally
        {
            // Freeze the decision before cleanup; late stdout cannot rewrite admission.
            startupDecisionUtc ??= DateTimeOffset.UtcNow;
            if (startupStamp is long started) startupElapsedMs ??= Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (status is not ("ready" or "startedWithoutSample"))
            {
                if (observer is not null) await observer.DisposeAsync();
                else if (process is not null)
                {
                    job?.Dispose();
                    try
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch { UnsafeRuns.TryAdd(runId, 0); }
                    finally { process.Dispose(); }
                }
                else job?.Dispose();
            }
            try
            {
                string[] stages = [];
                object[] receivedStages = [];
                bool stderr = false;
                if (observer is not null)
                    lock (observer.gate)
                    {
                        stages = observer.observed.ToArray();
                        receivedStages = observer.stageReceipts.Select(x => new { stage = x.Stage, receivedUtc = x.ReceivedUtc }).ToArray();
                        stderr = observer.stderrObserved;
                    }
                using var file = File.Open(Path.Combine(directory, names.Receipt), FileMode.CreateNew);
                JsonSerializer.Serialize(file, new
                {
                    schema = scope == "resume" ? "APP03_SETTLEMENT_SQL_OBSERVER_V1" : "DEV_SQL_OBSERVER_V1",
                    source, runId, profile, scope, tenant, pid, status, startedUtc,
                    endedUtc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds,
                    startupStages = stages, startupStageReceipts = receivedStages, stderrObserved = stderr, startupFailure = failure,
                    startupBudgetMs = startupBudget.TotalMilliseconds, jobAttachedUtc, handshakeStartedUtc, handshakeSentUtc,
                    handshakeElapsedMs, handshakeTransport = "syncPrivatePipe", startupPollMode = "dedicatedThread",
                    startupPollStartedUtc, startupPollCompletedUtc, startupDecisionUtc, startupElapsedMs,
                    readinessSource = startupProof is null ? null : "flushedSample",
                    startupProof = startupProof is null ? null : new
                    {
                        status = startupProof.Status, handshakeUtc = startupProof.HandshakeUtc,
                        childStartUtc = startupProof.ChildStartUtc, availableUtc = startupProof.AvailableUtc,
                        firstSampleStartedUtc = startupProof.FirstSampleStartedUtc, firstSampleUtc = startupProof.FirstSampleUtc
                    },
                    cleanup = observer?.cleanup ?? "notStarted", cleanupExitCode = observer?.exitCode,
                    implementation = "managedChild"
                });
            }
            catch { Notice(); }
        }
        return null;
    }

    private void OnOutput(string? line)
    {
        if (line is null || !line.StartsWith(Marker, StringComparison.Ordinal)) return;
        string stage = line[Marker.Length..];
        if (!Stages.Contains(stage, StringComparer.Ordinal)) return;
        lock (gate)
        {
            if (!observed.Contains(stage, StringComparer.Ordinal))
            {
                observed.Add(stage);
                stageReceipts.Add((stage, DateTimeOffset.UtcNow));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            cleanup = await DevSqlObserverProtocol.Reap(
                () => child.StandardInput.Close(), job.Dispose,
                () => { if (!child.HasExited) child.Kill(entireProcessTree: true); },
                () => child.WaitForExitAsync(), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2));
            if (cleanup == "unconfirmed") { UnsafeRuns.TryAdd(runId, 0); Notice(); }
            else exitCode = child.ExitCode;
        }
        catch
        {
            cleanup = "unconfirmed";
            UnsafeRuns.TryAdd(runId, 0);
            Notice();
        }
        finally
        {
            job.Dispose();
            child.Dispose();
            try
            {
                using var file = File.Open(Path.Combine(directory, receipt.Replace("-observer.json", "-cleanup.json", StringComparison.Ordinal)), FileMode.CreateNew);
                JsonSerializer.Serialize(file, new { schema = "DEV_SQL_OBSERVER_CLEANUP_V1", source, runId, profile, scope, tenant,
                    cleanup, exitCode, utc = DateTimeOffset.UtcNow });
            }
            catch { Notice(); }
        }
    }

    internal static async Task<int> RunChild(string root, string source, string runId, string profile, string scope, string tenant)
    {
        if (!Hosted || Environment.GetEnvironmentVariable("FMCG_DEV_SQL_CHILD") != "1") return 2;
        Emit("entered");
        string? directory = EvidenceDirectory(root, runId, profile, scope);
        if (directory is null || tenant is not ("tenant-a" or "tenant-b")) return 2;
        Emit("guarded");
        if (Console.ReadLine() != "start") return 2;
        var handshakeUtc = DateTimeOffset.UtcNow;
        Emit("handshake");
        // Read the parent pipe off the SQL sampling path. EOF means graceful stop;
        // the job object handles parent death/forced cleanup.
        // A blocking stdin EOF reader must not occupy a ThreadPool worker while
        // SqlClient initializes and opens the observer's own connection.
        var stop = Task.Factory.StartNew(() => Console.ReadLine(), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(scope == "resume" ? 240 : 90));
        var ct = deadline.Token;
        var run = new DemoRun(runId);
        var names = Names(profile, scope, tenant);
        string observationMode = DevSqlObserverEnvironment.ObservationMode(Environment.GetEnvironmentVariable,
            OperatingSystem.IsWindows(), profile, scope);
        bool confirmPlanWitness = observationMode == DevSqlObserverEnvironment.ConfirmMode;
        StreamWriter? writer = null;
        string phase = "file", reason = "unavailable", finalSampleStatus = "notAttempted";
        long stamp = Stopwatch.GetTimestamp();
        const int connectTimeoutSeconds = 2;
        DateTimeOffset? connectionStartedUtc = null, connectionEndedUtc = null;
        double? connectionElapsedMs = null;
        int connectionAttempts = 0;
        string connectionOutcome = "notAttempted";
        int? connectionSqlNumber = null, connectionSqlState = null, connectionSqlSeverity = null;
        object ConnectionEvidence() => new
        {
            mode = "syncChild", timeoutMs = connectTimeoutSeconds * 1000, attempts = connectionAttempts,
            outcome = connectionOutcome, startedUtc = connectionStartedUtc, endedUtc = connectionEndedUtc,
            elapsedMs = connectionElapsedMs, sqlNumber = connectionSqlNumber,
            sqlState = connectionSqlState, sqlSeverity = connectionSqlSeverity
        };
        try
        {
            writer = new StreamWriter(File.Open(Path.Combine(directory, names.Sample), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            Row(new { @event = "start", schema = "DEV_SQL_OBSERVER_V1", source, runId, profile, scope, tenant,
                pid = Environment.ProcessId, observerPid = Environment.ProcessId, handshakeUtc, observationMode,
                utc = DateTimeOffset.UtcNow, observerMs = 0 });
            Emit("file-open");
            phase = "connection";
            var settings = new SqlConnectionStringBuilder(run.Connection(tenant))
            { ConnectTimeout = connectTimeoutSeconds, ConnectRetryCount = 0, Pooling = false, ApplicationName = "DEV read observer" };
            await using var db = new SqlConnection(settings.ConnectionString);
            connectionStartedUtc = DateTimeOffset.UtcNow;
            long connectStamp = Stopwatch.GetTimestamp();
            try
            {
                // One non-pooled open, on the child startup thread. No async open
                // dispatch and no fallback endpoint, reconnect, or retry. The
                // provider timeout and parent/job reap still bound the attempt.
                connectionOutcome = DevSqlObserverProtocol.OpenOnce(
                    () => { connectionAttempts++; db.Open(); },
                    () => db.State == System.Data.ConnectionState.Open,
                    () => Stopwatch.GetElapsedTime(connectStamp),
                    TimeSpan.FromSeconds(connectTimeoutSeconds), ct);
            }
            catch (SqlException ex)
            {
                connectionOutcome = "sqlError";
                connectionSqlNumber = ex.Number; connectionSqlState = ex.State; connectionSqlSeverity = ex.Class;
                throw;
            }
            catch (OperationCanceledException) { connectionOutcome = "cancelled"; throw; }
            catch { connectionOutcome = "other"; throw; }
            finally
            {
                connectionEndedUtc = DateTimeOffset.UtcNow;
                connectionElapsedMs = Stopwatch.GetElapsedTime(connectStamp).TotalMilliseconds;
            }
            if (connectionOutcome != "opened") throw new InvalidOperationException("Diagnostic connection not admitted.");
            Emit("connection-open");
            phase = "ownership";
            const string ownership = """
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """;
            var identity = new { name = run.Name(tenant), id = run.Id, tenant };
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition(ownership, identity, commandTimeout: 1, cancellationToken: ct)) != 1)
                throw new InvalidOperationException();
            if (scope == "resume" &&
                await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.LocalApp03Session WHERE RunId=@id AND TenantId=@tenant
                    """, identity, commandTimeout: 1, cancellationToken: ct)) != 1)
                throw new InvalidOperationException();
            Emit("ownership-verified");
            phase = "visibility";
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT CASE WHEN IS_SRVROLEMEMBER('sysadmin')=1 OR
                    CASE WHEN TRY_CONVERT(int,SERVERPROPERTY('ProductMajorVersion'))>=16
                    THEN HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER PERFORMANCE STATE')
                    ELSE HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER STATE') END=1 THEN 1 ELSE 0 END
                """, commandTimeout: 1, cancellationToken: ct)) != 1)
                throw new InvalidOperationException();
            Emit("visibility-verified");
            phase = "sample";
            Row(new { @event = "available", sampleIntervalMs = 250, commandTimeoutMs = 1000,
                observationMode, connection = ConnectionEvidence(), utc = DateTimeOffset.UtcNow });
            Emit("sample-loop");
            bool first = true;
            var planCandidates = new Dictionary<ConfirmPlanKey, int>();
            bool candidateOverflow = false;
            string sampleSql = confirmPlanWitness ? ConfirmSampleSql
                : profile == "app02c3" && scope == "shipto" ? ShipToSampleSql : SampleSql;
            reason = "deadline";
            while (!ct.IsCancellationRequested)
            {
                if (writer.BaseStream.Position >= 2 * 1024 * 1024 - 64 * 1024) { reason = "sizeLimit"; break; }
                bool finalSample = stop.IsCompleted;
                DateTimeOffset begin = DateTimeOffset.UtcNow;
                string sampleStatus;
                try
                {
                    var rows = (await db.QueryAsync<SqlRow>(new CommandDefinition(sampleSql, commandTimeout: 1, cancellationToken: ct))).ToArray();
                    if (confirmPlanWitness)
                        foreach (var row in rows.Take(32))
                        {
                            if (!TryConfirmPlanKey(row, out var key)) continue;
                            if (planCandidates.TryGetValue(key, out int prior)) planCandidates[key] = Math.Max(prior, row.CpuMs);
                            else if (planCandidates.Count < 256) planCandidates.Add(key, row.CpuMs);
                            else candidateOverflow = true;
                        }
                    foreach (var row in rows)
                        if (row.WaitType.Length > 80 || row.WaitType.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))) row.WaitType = "other";
                    bool truncated = rows.Length > 32;
                    Row(new { @event = "sample", startedUtc = begin, utc = DateTimeOffset.UtcNow,
                        observerMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds,
                        truncated, finalSample, rows = rows.Take(32).ToArray() });
                    sampleStatus = truncated ? "startedWithoutSample" : "ready";
                    if (finalSample) finalSampleStatus = truncated ? "truncated" : "usable";
                }
                catch (SqlException ex) when (ex.Number == -2 && db.State == System.Data.ConnectionState.Open)
                {
                    Row(new { @event = "sampleUnavailable", startedUtc = begin, utc = DateTimeOffset.UtcNow,
                        sqlNumber = ex.Number, reason = "commandTimeout", finalSample });
                    sampleStatus = "startedWithoutSample";
                    if (finalSample) finalSampleStatus = "unavailable";
                }
                if (first) { Emit(sampleStatus); first = false; }
                if (finalSample) { reason = "parentEnded"; break; }
                await Task.WhenAny(stop, Task.Delay(250, ct));
            }
            if (confirmPlanWitness && reason == "parentEnded")
                await CaptureConfirmPlanMetadata(db, planCandidates, candidateOverflow, ct, Row);
            Row(new { @event = "stop", reason, finalSampleStatus, utc = DateTimeOffset.UtcNow });
            return reason == "parentEnded" ? 0 : 1;
        }
        catch (Exception ex)
        {
            try { Row(new { @event = "unavailable", phase, sqlNumber = ex is SqlException sql ? (int?)sql.Number : null,
                connection = ConnectionEvidence(), utc = DateTimeOffset.UtcNow }); } catch { }
            return 1;
        }
        finally { writer?.Dispose(); }

        void Row(object row)
        {
            if (writer is null) return;
            writer.WriteLine(JsonSerializer.Serialize(row, Json));
            writer.Flush();
        }
    }

    private static void Emit(string stage) => Console.WriteLine(Marker + stage);
    private static void Notice() { try { Console.Error.WriteLine("DEV SQL observer evidence/cleanup unavailable."); } catch { } }

    private sealed class SqlRow
    {
        public int Spid { get; set; }
        public int RequestId { get; set; }
        public string WaitType { get; set; } = "";
        public int WaitMs { get; set; }
        public int ElapsedMs { get; set; }
        public int CpuMs { get; set; }
        public long LogicalReads { get; set; }
        public string BlockerScope { get; set; } = "";
        public int? BlockerSpid { get; set; }
        public int? BlockerTransactions { get; set; }
        public int OpenTransactions { get; set; }
        public bool BlockerSleeping { get; set; }
        public string Family { get; set; } = "";
        public string LockKind { get; set; } = "";
        public string LockObject { get; set; } = "";
        public string? PlanHandle { get; set; }
        public string? QueryHash { get; set; }
        public string? QueryPlanHash { get; set; }
        public string? StatementHash { get; set; }
        public int? StatementStartOffset { get; set; }
        public int? StatementEndOffset { get; set; }
        public string? RequestStatus { get; set; }
        public string? RequestCommand { get; set; }
        public Guid? ConnectionId { get; set; }
        public long? TransactionId { get; set; }
    }

    // Same database/row/lock fences. New C1 allowlisted families and statement metadata only.
    private static readonly string ShipToSampleSql = SampleSql
        .Replace("CASE WHEN currentStatement.text LIKE '%INSERT dbo.SaleDelivery(%'", """
            CASE WHEN currentStatement.text LIKE '%FROM dbo.C1Command%' THEN 'C1CommandLookup'
                 WHEN currentStatement.text LIKE '%INSERT dbo.C1Command%' THEN 'C1CommandInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.C1ShipToSelection%' THEN 'C1ShipToInsert'
                 WHEN currentStatement.text LIKE '%sp_getapplock%' THEN 'ApplicationLock'
                 WHEN currentStatement.text LIKE '%INSERT dbo.SaleDelivery(%'
            """, StringComparison.Ordinal)
        .Replace("COALESCE(l.obj, 'none') AS lockObject", """
            COALESCE(l.obj, 'none') AS lockObject,
            CONVERT(varchar(130),r.plan_handle,2) AS planHandle,
            CONVERT(varchar(16),r.query_hash,2) AS queryHash,
            CONVERT(varchar(16),r.query_plan_hash,2) AS queryPlanHash,
            CONVERT(varchar(64),HASHBYTES('SHA2_256',currentStatement.text),2) AS statementHash,
            r.statement_start_offset AS statementStartOffset, r.statement_end_offset AS statementEndOffset,
            r.status AS requestStatus, r.command AS requestCommand, r.connection_id AS connectionId,
            r.transaction_id AS transactionId
            """, StringComparison.Ordinal)
        .Replace("WHEN 'BusinessCommand' THEN 'BusinessCommand'",
            "WHEN 'C1Command' THEN 'C1Command' WHEN 'C1ShipToSelection' THEN 'C1ShipToSelection' WHEN 'BusinessCommand' THEN 'BusinessCommand'",
            StringComparison.Ordinal);

    private const string SampleSql = """
        SELECT TOP (33) CAST(r.session_id AS int) AS spid, r.request_id AS requestId,
            COALESCE(r.wait_type, '') AS waitType, r.wait_time AS waitMs, r.total_elapsed_time AS elapsedMs,
            r.cpu_time AS cpuMs, r.logical_reads AS logicalReads,
            CASE WHEN COALESCE(r.blocking_session_id,0)=0 THEN 'none'
                 WHEN b.session_id IS NULL THEN 'unresolved' ELSE 'sameDatabase' END AS blockerScope,
            CAST(b.session_id AS int) AS blockerSpid, b.open_transaction_count AS blockerTransactions,
            r.open_transaction_count AS openTransactions,
            CAST(CASE WHEN b.status='sleeping' THEN 1 ELSE 0 END AS bit) AS blockerSleeping,
            CASE WHEN currentStatement.text LIKE '%INSERT dbo.SaleDelivery(%' THEN 'D2InsertSaleDelivery'
                 WHEN currentStatement.text LIKE '%INSERT dbo.DeliveryStockIssue(%' THEN 'D2InsertStockIssue'
                 WHEN currentStatement.text LIKE '%INSERT dbo.ReceivableOpenItem(%' THEN 'D2InsertReceivable'
                 WHEN txt.text LIKE '%SELECT t.Id AS TripId,t.Code AS Label,%'
                      AND txt.text LIKE '%dbo.C4DeliveryWriter%' THEN 'D2TripList'
                 WHEN txt.text LIKE '%SELECT t.Id,t.Code,CASE WHEN @Field=1%' AND txt.text LIKE '%dbo.C4DeliveryWriter%' THEN 'C4TripList'
                 WHEN txt.text LIKE '%FROM dbo.App02ActorRoleGrant WITH(UPDLOCK,HOLDLOCK)%' THEN 'RoleCheck'
                 WHEN txt.text LIKE '%SELECT Nonce FROM dbo.App00ScratchMarker%' AND txt.text LIKE '%dbo.C3TripWriter%' THEN 'D1Catalog'
                 WHEN txt.text LIKE '%FROM dbo.Customer WHERE TenantId=@Tenant AND IsActive=1 ORDER BY Code%'
                      AND txt.text LIKE '%@CurrentDayOnly%' AND txt.text LIKE '%@Settlement%' THEN 'C2Catalog'
                 WHEN txt.text LIKE '%SELECT u.SkuId,u.UomCode,u.Factor,u.Step FROM dbo.F03Unit u%' THEN 'C2Units'
                 WHEN txt.text LIKE '%FROM dbo.SaleDelivery%' THEN 'SaleDelivery'
                 WHEN txt.text LIKE '%dbo.BusinessSource%' THEN 'BusinessSource'
                 WHEN txt.text LIKE '%dbo.TripManifestLine%' THEN 'Manifest'
                 WHEN txt.text LIKE '%FROM dbo.App02ActorRoleGrant WITH (HOLDLOCK)%'
                      AND txt.text LIKE '%@Sales%' AND txt.text LIKE '%@Warehouse%' THEN 'C2RoleCheck'
                 ELSE 'Other' END AS family,
            COALESCE(l.kind, 'none') AS lockKind, COALESCE(l.obj, 'none') AS lockObject
        FROM sys.dm_exec_requests r
        LEFT JOIN sys.dm_exec_sessions b ON b.session_id=r.blocking_session_id AND b.database_id=DB_ID()
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) txt
        OUTER APPLY (SELECT SUBSTRING(txt.text, (COALESCE(r.statement_start_offset,0)/2)+1,
            CASE WHEN r.statement_end_offset IS NULL OR r.statement_end_offset=-1 THEN DATALENGTH(txt.text)/2
                 WHEN r.statement_end_offset>=r.statement_start_offset THEN (r.statement_end_offset-r.statement_start_offset)/2+1
                 ELSE 0 END) AS text) currentStatement
        OUTER APPLY (
            SELECT TOP (1)
                CASE WHEN locks.resource_type IN ('KEY','RID','PAGE','OBJECT','APPLICATION') THEN locks.resource_type ELSE 'other' END AS kind,
                CASE COALESCE(OBJECT_NAME(p.object_id,DB_ID()),
                        CASE WHEN locks.resource_type='OBJECT' THEN OBJECT_NAME(TRY_CONVERT(int,locks.resource_associated_entity_id),DB_ID()) END)
                    WHEN 'App02ActorRoleGrant' THEN 'App02ActorRoleGrant' WHEN 'Trip' THEN 'Trip'
                    WHEN 'Customer' THEN 'Customer' WHEN 'Sku' THEN 'Sku'
                    WHEN 'StockLocation' THEN 'StockLocation' WHEN 'StockPool' THEN 'StockPool'
                    WHEN 'F03Unit' THEN 'F03Unit' WHEN 'SaleDelivery' THEN 'SaleDelivery'
                    WHEN 'DeliveryStockIssue' THEN 'DeliveryStockIssue' WHEN 'ReceivableOpenItem' THEN 'ReceivableOpenItem'
                    WHEN 'BusinessCommand' THEN 'BusinessCommand' WHEN 'BusinessSource' THEN 'BusinessSource'
                    ELSE 'other' END AS obj
            FROM sys.dm_tran_locks locks
            LEFT JOIN sys.partitions p ON locks.resource_type IN ('KEY','RID','PAGE')
                AND p.hobt_id=locks.resource_associated_entity_id
            WHERE locks.resource_database_id=DB_ID() AND locks.request_session_id=r.session_id
                AND locks.request_status IN ('WAIT','CONVERT','LOW_PRIORITY_WAIT','LOW_PRIORITY_CONVERT')
            ORDER BY locks.resource_type
        ) l
        WHERE r.database_id=DB_ID() AND r.session_id<>@@SPID AND r.session_id>0
        ORDER BY CASE WHEN r.blocking_session_id<>0 THEN 0 ELSE 1 END, r.total_elapsed_time DESC, r.session_id;
        """;
}
