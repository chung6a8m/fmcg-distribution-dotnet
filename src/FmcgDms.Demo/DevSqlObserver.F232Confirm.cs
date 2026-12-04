using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

internal sealed partial class DevSqlObserver
{
    // Additional observation is restricted to the dedicated hosted setup
    // scope. Query/plan handles, offsets and hashes are not SQL text.
    private static readonly string ConfirmSampleSql = SampleSql
        .Replace("r.cpu_time AS cpuMs, r.logical_reads AS logicalReads,",
            """
            r.cpu_time AS cpuMs, r.logical_reads AS logicalReads,
            CONVERT(varchar(128),r.plan_handle,2) AS planHandle,
            CONVERT(varchar(16),r.query_hash,2) AS queryHash,
            CONVERT(varchar(16),r.query_plan_hash,2) AS queryPlanHash,
            CONVERT(varchar(64),HASHBYTES('SHA2_256',currentStatement.text),2) AS statementHash,
            r.statement_start_offset AS statementStartOffset,r.statement_end_offset AS statementEndOffset,
            CASE WHEN r.status IN ('running','runnable','suspended','sleeping','background','rollback','pending')
                THEN r.status ELSE 'other' END AS requestStatus,
            CASE WHEN r.command IN ('SELECT','INSERT','UPDATE','DELETE','EXECUTE','EXECUTE RPC','COMMIT TRANSACTION','ROLLBACK TRANSACTION')
                THEN r.command ELSE 'other' END AS requestCommand,
            r.connection_id AS connectionId,r.transaction_id AS transactionId,
            """, StringComparison.Ordinal)
        .Replace("CASE WHEN currentStatement.text LIKE '%INSERT dbo.SaleDelivery(%'",
            """
            CASE WHEN currentStatement.text LIKE '%INSERT dbo.AOrder(%'
                    AND currentStatement.text LIKE '%AT TIME ZONE%' THEN 'C2ConfirmOrderTimeZone'
                 WHEN currentStatement.text LIKE '%INSERT dbo.AOrder(%' THEN 'C2ConfirmOrderInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.ShipToSnapshot(%' THEN 'C2ConfirmShipToInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.C2Confirmation(%' THEN 'C2ConfirmBindingInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.AOrderLine(%' THEN 'C2ConfirmLineInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.AConfirmedLineSnapshot(%' THEN 'C2ConfirmLineSnapshot'
                 WHEN currentStatement.text LIKE '%INSERT dbo.C2LinePolicy(%' THEN 'C2ConfirmLinePolicy'
                 WHEN currentStatement.text LIKE '%FROM dbo.C2OrderDraft d%' THEN 'C2ConfirmDraftRead'
                 WHEN currentStatement.text LIKE '%FROM dbo.C2OrderDraftLine l%' THEN 'C2ConfirmLinesRead'
                 WHEN currentStatement.text LIKE '%FROM dbo.C2CommercialPolicy%' THEN 'C2ConfirmPolicyRead'
                 WHEN currentStatement.text LIKE '%FROM dbo.C1ShipToSelection%' THEN 'C2ConfirmSelectionRead'
                 WHEN currentStatement.text LIKE '%FROM dbo.C2Confirmation%' THEN 'C2ConfirmBindingRead'
                 WHEN currentStatement.text LIKE '%INSERT dbo.BusinessSourceLine(%' THEN 'BusinessSourceLineInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.BusinessSource(%' THEN 'BusinessSourceInsert'
                 WHEN currentStatement.text LIKE '%INSERT dbo.BusinessCommand(%' THEN 'BusinessCommandInsert'
                 WHEN currentStatement.text LIKE '%UPDATE dbo.BusinessCommand%' THEN 'BusinessCommandComplete'
                 WHEN currentStatement.text LIKE '%INSERT dbo.SaleDelivery(%'
            """, StringComparison.Ordinal);

    private sealed record ConfirmPlanKey(string PlanHandle, int StatementStartOffset, int StatementEndOffset);

    private static bool TryConfirmPlanKey(SqlRow row, out ConfirmPlanKey key)
    {
        key = null!;
        if (row.PlanHandle is not { Length: >= 2 and <= 128 } handle || handle.Length % 2 != 0 ||
            handle.All(c => c == '0') || handle.Any(c => !char.IsAsciiHexDigit(c)) ||
            row.StatementStartOffset is not int start || start < 0 ||
            row.StatementEndOffset is not int end || (end != -1 && end < start)) return false;
        key = new(handle, start, end);
        return true;
    }

    private sealed class ConfirmPlanRow
    {
        public string PlanHandle { get; set; } = "";
        public int StatementStartOffset { get; set; }
        public int StatementEndOffset { get; set; }
        public string CacheStatus { get; set; } = "";
        public int? DatabaseId { get; set; }
        public string? QueryHash { get; set; }
        public string? QueryPlanHash { get; set; }
        public long? PlanGenerationNum { get; set; }
        public long? ExecutionCount { get; set; }
        public long? TotalWorkerUs { get; set; }
        public long? LastWorkerUs { get; set; }
        public long? LastElapsedUs { get; set; }
        public long? LastLogicalReads { get; set; }
        public DateTime? CreationTimeServerLocal { get; set; }
        public DateTime? LastExecutionTimeServerLocal { get; set; }
        public int? CompileCpuMs { get; set; }
        public int? CompileTimeMs { get; set; }
        public int? CompileMemoryKb { get; set; }
    }

    // One bounded cache lookup, after the final sample. Prioritize CPU-active
    // candidates. Plan metadata is cache-level, not per-request attribution.
    // Never export the plan XML, SQL text, query parameters or plan objects.
    private static async Task CaptureConfirmPlanMetadata(SqlConnection db,
        Dictionary<ConfirmPlanKey, int> candidates, bool overflow, CancellationToken ct, Action<object> row)
    {
        var keys = candidates.OrderByDescending(k => k.Value).ThenBy(k => k.Key.PlanHandle, StringComparer.Ordinal)
            .ThenBy(k => k.Key.StatementStartOffset).ThenBy(k => k.Key.StatementEndOffset)
            .Take(16).Select(k => k.Key).ToArray();
        var start = DateTimeOffset.UtcNow;
        try
        {
            var rows = keys.Length == 0 ? Array.Empty<ConfirmPlanRow>() :
                (await db.QueryAsync<ConfirmPlanRow>(new CommandDefinition(ConfirmPlanSql,
                    new { keys = JsonSerializer.Serialize(keys, Json) }, commandTimeout: 1, cancellationToken: ct))).ToArray();
            row(new { @event = "confirmPlanMetadata", status = keys.Length == 0 ? "noPlanHandleObserved" : "observed",
                candidateCount = candidates.Count, candidateOverflow = overflow, selected = keys,
                startedUtc = start, utc = DateTimeOffset.UtcNow, rows });
        }
        catch (Exception ex)
        {
            row(new { @event = "confirmPlanMetadata", status = "unavailable",
                candidateCount = candidates.Count, candidateOverflow = overflow, selected = keys,
                startedUtc = start, utc = DateTimeOffset.UtcNow,
                sqlNumber = ex is SqlException sql ? (int?)sql.Number : null,
                failureType = ex.GetType().Name });
        }
    }

    private const string ConfirmPlanSql = """
        WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
        SELECT k.planHandle,k.statementStartOffset,k.statementEndOffset,
            CASE WHEN a.dbid IS NULL OR a.dbid<>DB_ID() THEN 'CACHE_MISS_OR_OTHER_DB'
                 WHEN q.plan_handle IS NULL THEN 'STATEMENT_CACHE_MISS'
                 ELSE 'MATCHED' END AS cacheStatus,
            CASE WHEN a.dbid=DB_ID() THEN a.dbid END AS databaseId,
            CONVERT(varchar(16),q.query_hash,2) AS queryHash,
            CONVERT(varchar(16),q.query_plan_hash,2) AS queryPlanHash,
            q.plan_generation_num AS planGenerationNum,q.execution_count AS executionCount,
            q.total_worker_time AS totalWorkerUs,q.last_worker_time AS lastWorkerUs,
            q.last_elapsed_time AS lastElapsedUs,q.last_logical_reads AS lastLogicalReads,
            q.creation_time AS creationTimeServerLocal,q.last_execution_time AS lastExecutionTimeServerLocal,
            p.planXml.value('(//QueryPlan/@CompileCPU)[1]', 'int') AS compileCpuMs,
            p.planXml.value('(//QueryPlan/@CompileTime)[1]', 'int') AS compileTimeMs,
            p.planXml.value('(//QueryPlan/@CompileMemory)[1]', 'int') AS compileMemoryKb
        FROM OPENJSON(@keys) WITH (planHandle varchar(128),statementStartOffset int,statementEndOffset int) k
        CROSS APPLY (SELECT TRY_CONVERT(varbinary(64),k.planHandle,2) AS handle) h
        OUTER APPLY (SELECT TOP (1) TRY_CONVERT(int,pa.value) AS dbid
            FROM sys.dm_exec_plan_attributes(h.handle) pa WHERE pa.attribute='dbid') a
        OUTER APPLY (SELECT TOP (1) s.plan_handle,s.statement_start_offset,s.statement_end_offset,
            s.query_hash,s.query_plan_hash,s.plan_generation_num,s.execution_count,s.total_worker_time,
            s.last_worker_time,s.last_elapsed_time,s.last_logical_reads,s.creation_time,s.last_execution_time
            FROM sys.dm_exec_query_stats s WHERE a.dbid=DB_ID() AND s.plan_handle=h.handle
                AND s.statement_start_offset=k.statementStartOffset AND s.statement_end_offset=k.statementEndOffset
            ORDER BY s.last_execution_time DESC) q
        OUTER APPLY sys.dm_exec_text_query_plan(q.plan_handle,q.statement_start_offset,q.statement_end_offset) qp
        OUTER APPLY (SELECT TRY_CONVERT(xml,qp.query_plan) AS planXml) p;
        """;
}
