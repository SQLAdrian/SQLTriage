/* In the name of God, the Merciful, the Compassionate */

using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SQLTriage.Data.Services;

/// <summary>
/// Builds a review-only script that cancels a hard-coded <c>OPTION (FAST n)</c> on one Query Store query, in the
/// <see cref="MaintenanceScriptService"/> pattern: the app runs only the read-only diagnose SELECTs, and the script is
/// text the user copies or downloads. SQLTriage never executes it and never writes to the server (lane hint-override,
///
/// <para><b>Invariants</b> (each held by a test in <c>HintOverrideScriptServiceTests</c>):</para>
/// <list type="bullet">
/// <item><b>I-3</b> no script leaves a from-handle guide in place: that guide FORCES the current plan (its hints are the
/// plan XML). The fix section creates it, reads it, drops it, and only then creates the <c>@hints = NULL</c> guide.</item>
/// <item><b>I-2</b> no fix or verify section references <c>query_hash</c>, which changes when the hint is stripped,
/// including by a guide that was already there before the script ran (fix round 1, FX1: the client's cache lookup
/// found no row). The verify section matches plan-cache rows by <c>query_plan_hash</c>; the fix section matches the
/// cache to Query Store by <c>statement_sql_handle</c> (<see cref="PlanCacheByStatementHandle"/>). Guarded by
/// HintOverrideScriptServiceTests (G2 and G2b).</item>
/// <item><b>I-9</b> no script is built while a plan guide already applies to the statement: the app names the guide
/// and its hints instead (<see cref="ExistingGuideRefusal"/>). And every fix section checks again, FIRST, and stops
/// itself if one applies by the time it runs, because <c>sp_create_plan_guide_from_handle</c> does NOT refuse a
/// second guide on the same statement (PROVED on SQL Server 2025 17.0.1135.8, AG2: meta
/// <c>evidence/fast-n-override-2026-09-29/stmt-handle-proof-2026-09-30/stmt-handle-proof.AG2.out</c>, phase 3).
/// Which of two matching guides SQL Server then uses is UNTESTED. Guarded by HintOverrideScriptServiceTests (FX1 and
/// G6).</item>
/// <item><b>I-4</b> the fix is never offered without the cancelled-runs verdict beside it; a Network IO or Lock verdict
/// produces no fix section at all. The verdict's "the fix is offered" sentence appears only when the result carries a
/// fix section (fix round 2, R2-1 item 7).</item>
/// <item><b>I-10</b> every plan-cache read in a fix or verify section is limited to the target database
/// (<see cref="ThisDatabaseOnly"/>), and every undo EXEC runs only under <c>IF @run_undo = 1</c>, a variable declared
/// 0, so running the whole file does not undo (fix round 2, R2-2 and R2-3). Guarded by HintOverrideScriptServiceTests
/// (R2_2 and R2_3).</item>
/// <item><b>I-8</b> every guide the script names starts <see cref="GuideNamePrefix"/>, and the undo drops the name the
/// fix created.</item>
/// <item><b>I-1 (stage 1 scope)</b> plan-guide and Query Store hints REPLACE the whole OPTION clause, so the fix is offered
/// only when the parsed clause is exactly one <c>FAST n</c>. Restating other hints is a follow-up.</item>
/// </list>
/// </summary>
public sealed class HintOverrideScriptService
{
    /// <summary>Every guide this script creates is named with this prefix (A4), so a later check and the undo can
    /// tell the app's own guides from anyone else's. Guarded by HintOverrideScriptServiceTests (G4).</summary>
    public const string GuideNamePrefix = "SQLT_";

    /// <summary>
    /// The verdict thresholds. The handoff proposed both (aborted share at least 50% of the query's duration, and
    /// an absolute floor so a handful of cancels on a rarely run query is not a pattern). The window is the one
    /// the reused diagnose SQL reads: everything Query Store retains for this query.
    /// </summary>
    public const double CancelledShareThreshold = 0.50;

    /// <summary>The absolute floor on cancelled-run time, over the same window. Below it there is too little
    /// cancelled time to judge, however large its share, and no fix is offered.</summary>
    public static readonly TimeSpan CancelledDurationFloor = TimeSpan.FromHours(1);

    /// <summary>
    /// Fix round 2 (R2-1): the share of the cancelled runs' OWN duration that CPU time, or one wait category, must
    /// reach before it explains those runs. Waits cannot carry the verdict alone: CPU work records almost no wait
    /// (live, OLD2017 query 890: 31,013 of 31,457 ms on CPU, largest wait 1.5%; meta
    /// <c>evidence/hint-override-2026-09-29/verify/diag890.OLD2017.out</c>).
    /// </summary>
    public const double ExplainedShare = 0.50;

    private readonly ILogger<HintOverrideScriptService> _logger;
    private readonly ServerConnectionManager _connectionManager;

    public HintOverrideScriptService(ILogger<HintOverrideScriptService> logger, ServerConnectionManager connectionManager)
    {
        _logger = logger;
        _connectionManager = connectionManager;
    }

    // ── Model ────────────────────────────────────────────────────────────────

    /// <summary>One row of the reused diagnose query 1a: one Query Store execution type (Regular, Aborted or
    /// Exception). Duration and CPU are milliseconds, converted once from Query Store's microseconds, in the SQL.</summary>
    public sealed record RunRow(string ExecutionType, long Runs, double AvgDurationMs, double AvgCpuMs);

    /// <summary>One row of the reused diagnose query 1b (SQL Server 2017 and later). Milliseconds, as stored.</summary>
    public sealed record WaitRow(string ExecutionType, string Category, double WaitMs);

    /// <summary>The verdict (fix round 2, R2-1). Branch numbers are the brief's.</summary>
    public enum CancelVerdict
    {
        /// <summary>Query Store holds no runs for the query.</summary>
        NoRuns,
        /// <summary>Branch 3: cancelled runs are under <see cref="CancelledShareThreshold"/> of the query's time. The
        /// fix is offered and judged on the completed runs.</summary>
        CancelsDoNotDominate,
        /// <summary>Branch 2: the share is at or over the threshold and cancelled time is under
        /// <see cref="CancelledDurationFloor"/>. Too little to judge. No fix.</summary>
        TooLittleCancelledTime,
        /// <summary>Branches 4 and 5: CPU time is at least <see cref="ExplainedShare"/> of the cancelled runs' time.
        /// The fix is offered.</summary>
        BusyOnServer,
        /// <summary>Branch 4: Network IO is at least <see cref="ExplainedShare"/> of the cancelled runs' time: the app
        /// held the result open, then cancelled. Do not apply.</summary>
        AppHeldResults,
        /// <summary>Branch 4: Lock waits are at least <see cref="ExplainedShare"/> of the cancelled runs' time. No fix.</summary>
        Blocking,
        /// <summary>Branch 4: CPU time plus Buffer IO waits are at least <see cref="ExplainedShare"/> of the cancelled
        /// runs' time. The fix is offered.</summary>
        RealWork,
        /// <summary>Branches 4 and 5: nothing reaches <see cref="ExplainedShare"/>, or SQL Server before 2017 records no
        /// wait split and CPU does not. No fix.</summary>
        CannotTell,
    }

    /// <summary>What <see cref="Diagnose"/> measured. Every share is a fraction: <see cref="CancelledShare"/> and
    /// <see cref="CompletedShare"/> of ALL runs' duration, the rest of the cancelled runs' own duration. A share is
    /// null when its denominator is zero, and the wait shares are null before SQL Server 2017.</summary>
    public sealed record CancelDiagnosis(
        long CompletedRuns, double? CompletedAvgMs,
        long CancelledRuns, double? CancelledAvgMs,
        long FailedRuns,
        double? CancelledShare,
        double? CompletedShare,
        TimeSpan CancelledTotal,
        bool WaitSplitAvailable,
        double? CpuShare,
        double? NetworkIoShare,
        double? LockShare,
        double? BufferIoShare,
        double? CpuAndBufferIoShare,
        double? UnexplainedShare,
        string? MainCancelledWait,
        CancelVerdict Verdict)
    {
        /// <summary>Only these three verdicts may carry a fix section (I-4).</summary>
        public bool FixOffered => Verdict is CancelVerdict.CancelsDoNotDominate or CancelVerdict.BusyOnServer or CancelVerdict.RealWork;
    }

    /// <summary>What the read-only diagnose found. Built by <see cref="GenerateAsync"/>, or by hand in tests.</summary>
    public sealed record HintOverrideFacts
    {
        public string ServerName { get; init; } = "";
        public string Database { get; init; } = "";
        public long QueryId { get; init; }
        public long PlanId { get; init; }
        public int ProductMajor { get; init; }
        public int EngineEdition { get; init; }
        public string? QueryText { get; init; }
        public string? ParameterizationType { get; init; }
        public long ObjectId { get; init; }
        public bool PlanBelongsToQuery { get; init; }
        public string? QueryStoreState { get; init; }
        /// <summary>A plan guide that already applies to the statement: named in the plan XML, or found in
        /// sys.plan_guides by its statement text.</summary>
        public string? ExistingPlanGuide { get; init; }
        /// <summary>The PlanGuideDB the plan XML names, when the guide was found there.</summary>
        public string? ExistingPlanGuideDatabase { get; init; }
        /// <summary>The guide's hints as sys.plan_guides holds them. Null with <see cref="ExistingPlanGuideHintsRead"/>
        /// true means @hints = NULL.</summary>
        public string? ExistingPlanGuideHints { get; init; }
        /// <summary>True when sys.plan_guides returned the guide's row, so its hints and state are known.</summary>
        public bool ExistingPlanGuideHintsRead { get; init; }
        public bool? ExistingPlanGuideDisabled { get; init; }
        public bool ExistingQueryStoreHint { get; init; }
        public IReadOnlyList<RunRow> Runs { get; init; } = Array.Empty<RunRow>();
        public bool WaitSplitAvailable { get; init; }
        public IReadOnlyList<WaitRow> Waits { get; init; } = Array.Empty<WaitRow>();
    }

    public enum ScriptRoute { None, PlanGuide, QueryStoreHint }

    public sealed record HintOverrideResult(
        CancelDiagnosis? Diagnosis, string VerdictText, string? RefusalText, string? Script, ScriptRoute Route)
    {
        public string FileName { get; init; } = "sqlt-hint-override.sql";
    }

    // ── Read (the only SQL the app runs: read-only) ──────────────────────────

    /// <summary>The reused diagnose query 1a (client script section 1, meta
    /// <c>evidence/fast-n-override-2026-09-29/client-script/fast10-override-2208956.sql</c>:14-24), parameterised.</summary>
    internal const string RunsSql = @"
SELECT rs.execution_type_desc,
       SUM(rs.count_executions) AS runs,
       CAST(SUM(rs.avg_duration * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000.0 AS decimal(18,1)) AS avg_duration_ms,
       CAST(SUM(rs.avg_cpu_time * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) / 1000.0 AS decimal(18,1)) AS avg_cpu_ms,
       CAST(SUM(rs.avg_logical_io_reads * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS decimal(18,0)) AS avg_reads_8k_pages,
       CAST(SUM(rs.avg_rowcount * rs.count_executions) / NULLIF(SUM(rs.count_executions), 0) AS decimal(18,0)) AS avg_rows_returned,
       CAST(MAX(rs.max_duration) / 1000.0 AS decimal(18,1)) AS max_duration_ms
FROM sys.query_store_plan p
JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
WHERE p.query_id = @query_id
GROUP BY rs.execution_type_desc;";

    /// <summary>The reused diagnose query 1b (client script :27-32). SQL Server 2017 and later only: run it only
    /// after <see cref="WaitViewExistsSql"/> says the view exists, because a static reference fails the batch on 2016.</summary>
    internal const string WaitsSql = @"
SELECT ws.execution_type_desc, ws.wait_category_desc, SUM(ws.total_query_wait_time_ms) AS wait_ms
FROM sys.query_store_plan p
JOIN sys.query_store_wait_stats ws ON ws.plan_id = p.plan_id
WHERE p.query_id = @query_id
GROUP BY ws.execution_type_desc, ws.wait_category_desc
ORDER BY ws.execution_type_desc, wait_ms DESC;";

    internal const string WaitViewExistsSql = "SELECT CASE WHEN OBJECT_ID(N'sys.query_store_wait_stats') IS NULL THEN 0 ELSE 1 END;";
    internal const string HintViewExistsSql = "SELECT CASE WHEN OBJECT_ID(N'sys.query_store_query_hints') IS NULL THEN 0 ELSE 1 END;";

    private const string ServerSql =
        "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int), CAST(SERVERPROPERTY('EngineEdition') AS int);";

    private const string QuerySql = @"
SELECT q.object_id, q.query_parameterization_type_desc, qt.query_sql_text
FROM sys.query_store_query q
JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
WHERE q.query_id = @query_id;";

    private const string PlanSql = "SELECT COUNT(*) FROM sys.query_store_plan WHERE plan_id = @plan_id AND query_id = @query_id;";

    private const string StateSql = "SELECT actual_state_desc FROM sys.database_query_store_options;";

    /// <summary>I-9, step 1: the plan XML Query Store kept for the given plan and for the query's most recently run
    /// plan, newest first. The app parses it with <see cref="ExistingGuideInPlanXml"/>, the parse the plan viewer uses.</summary>
    private const string GuidePlansSql = @"
SELECT p.plan_id, p.query_plan
FROM sys.query_store_plan p
WHERE p.query_id = @query_id
  AND (p.plan_id = @plan_id
       OR p.plan_id = (SELECT TOP (1) p2.plan_id FROM sys.query_store_plan p2 WHERE p2.query_id = @query_id ORDER BY p2.last_execution_time DESC))
ORDER BY p.last_execution_time DESC;";

    /// <summary>I-9, step 2 when the plan XML named a guide: its state and hints.</summary>
    private const string GuideByNameSql = "SELECT name, is_disabled, hints FROM sys.plan_guides WHERE name = @guide_name;";

    /// <summary>
    /// A guide whose statement text matches the query's, as ONE fragment shared by the app's read
    /// (<see cref="GuideByTextSql"/>) and every generated fix section. Query Store stores a parameterised statement
    /// as "(@p int)SELECT ..." and a guide stores "SELECT ...", so the guide's text must END the Query Store text.
    /// LEN drops trailing spaces, hence the "+ N'.'" and "- 1". Expects aliases qt (sys.query_store_query_text) and
    /// pg (sys.plan_guides). Its behaviour on a live server is UNTESTED; a false match refuses, which is the safe side.
    /// </summary>
    internal const string GuideTextMatch =
        "RIGHT(qt.query_sql_text, LEN(pg.query_text + N'.') - 1) COLLATE DATABASE_DEFAULT = pg.query_text COLLATE DATABASE_DEFAULT AND DATALENGTH(pg.query_text) > 0";

    /// <summary>I-9, step 2 when no plan XML named a guide: a guide in this database whose text matches.</summary>
    private const string GuideByTextSql = @"
SELECT TOP (1) pg.name, pg.is_disabled, pg.hints
FROM sys.query_store_query q
JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id
JOIN sys.plan_guides pg ON " + GuideTextMatch + @"
WHERE q.query_id = @query_id
ORDER BY pg.plan_guide_id;";

    private const string HintSql = "SELECT COUNT(*) FROM sys.query_store_query_hints WHERE query_id = @query_id;";

    /// <summary>
    /// Reads the facts (read-only SELECTs under the session-safety preamble), then renders. A read that fails is
    /// reported in plain words and no script is produced.
    /// </summary>
    public async Task<HintOverrideResult> GenerateAsync(
        string connectionId, string serverName, string database, long queryId, long planId, CancellationToken ct = default)
    {
        var conn = _connectionManager.GetConnection(connectionId);
        if (conn is null || !conn.GetServerList().Any(s => string.Equals(s, serverName, StringComparison.OrdinalIgnoreCase)))
            return Refused($"No connection named {serverName} is configured.");
        if (string.IsNullOrWhiteSpace(database))
            return Refused("Choose the database the app connects to. A plan guide lives in the database the query runs in.");

        HintOverrideFacts facts;
        try
        {
            facts = await ReadFactsAsync(conn.GetConnectionString(serverName, database), serverName, database, queryId, planId, ct);
        }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct))
        {
            CancellationClassifier.LogCoincident(_logger, cancelEx);
            if (ct.IsCancellationRequested && cancelEx is not OperationCanceledException) throw new OperationCanceledException("Operation cancelled", cancelEx, ct);
            throw;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or TimeoutException)
        {
            _logger.LogWarning(ex, "HintOverrideScriptService: the diagnose read failed on {Server}/{Database}", serverName, database);
            return Refused($"The read-only diagnose failed on {serverName}, database {database}: {SafeErrorText.ForSharedStore(ex, _logger)}");
        }
        return Render(facts);
    }

    private static async Task<HintOverrideFacts> ReadFactsAsync(
        string connectionString, string serverName, string database, long queryId, long planId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync(ct);
        await SqlSessionSafety.ApplyAsync(cn, cancellationToken: ct);

        int major = 0, edition = 0;
        await using (var cmd = new SqlCommand(ServerSql, cn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                major = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                edition = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            }
        }

        long objectId = 0;
        string? parameterization = null, text = null;
        await using (var cmd = new SqlCommand(QuerySql, cn) { CommandTimeout = 30 })
        {
            cmd.Parameters.AddWithValue("@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                objectId = r.IsDBNull(0) ? 0 : Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture);
                parameterization = r.IsDBNull(1) ? null : r.GetString(1);
                text = r.IsDBNull(2) ? null : r.GetString(2);
            }
        }

        bool planBelongs;
        await using (var cmd = new SqlCommand(PlanSql, cn) { CommandTimeout = 30 })
        {
            cmd.Parameters.AddWithValue("@query_id", queryId);
            cmd.Parameters.AddWithValue("@plan_id", planId);
            planBelongs = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }

        string? state;
        await using (var cmd = new SqlCommand(StateSql, cn) { CommandTimeout = 30 })
            state = await cmd.ExecuteScalarAsync(ct) as string;

        string? guide = null, guideDb = null, guideHints = null;
        bool guideRead = false;
        bool? guideDisabled = null;
        await using (var cmd = new SqlCommand(GuidePlansSql, cn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@query_id", queryId);
            cmd.Parameters.AddWithValue("@plan_id", planId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (guide is null && await r.ReadAsync(ct))
                if (!r.IsDBNull(1)) (guide, guideDb) = ExistingGuideInPlanXml(r.GetString(1));
        }
        await using (var cmd = new SqlCommand(guide is null ? GuideByTextSql : GuideByNameSql, cn) { CommandTimeout = 60 })
        {
            if (guide is null) cmd.Parameters.AddWithValue("@query_id", queryId);
            else cmd.Parameters.AddWithValue("@guide_name", guide);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                guide = r.GetString(0);
                guideDisabled = r.GetBoolean(1);
                guideHints = r.IsDBNull(2) ? null : r.GetString(2);
                guideRead = true;
            }
        }

        bool hint = false;
        await using (var cmd = new SqlCommand(HintViewExistsSql, cn) { CommandTimeout = 30 })
        {
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1)
            {
                await using var hc = new SqlCommand(HintSql, cn) { CommandTimeout = 30 };
                hc.Parameters.AddWithValue("@query_id", queryId);
                hint = Convert.ToInt32(await hc.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
            }
        }

        var runs = new List<RunRow>();
        await using (var cmd = new SqlCommand(RunsSql, cn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                runs.Add(new RunRow(
                    r.GetString(0),
                    Convert.ToInt64(r.GetValue(1), CultureInfo.InvariantCulture),
                    r.IsDBNull(2) ? 0 : Convert.ToDouble(r.GetValue(2), CultureInfo.InvariantCulture),
                    r.IsDBNull(3) ? 0 : Convert.ToDouble(r.GetValue(3), CultureInfo.InvariantCulture)));
        }

        bool split;
        await using (var cmd = new SqlCommand(WaitViewExistsSql, cn) { CommandTimeout = 30 })
            split = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;

        var waits = new List<WaitRow>();
        if (split)
        {
            await using var cmd = new SqlCommand(WaitsSql, cn) { CommandTimeout = 60 };
            cmd.Parameters.AddWithValue("@query_id", queryId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                waits.Add(new WaitRow(r.GetString(0), r.GetString(1),
                    r.IsDBNull(2) ? 0 : Convert.ToDouble(r.GetValue(2), CultureInfo.InvariantCulture)));
        }

        return new HintOverrideFacts
        {
            ServerName = serverName, Database = database, QueryId = queryId, PlanId = planId,
            ProductMajor = major, EngineEdition = edition, QueryText = text, ParameterizationType = parameterization,
            ObjectId = objectId, PlanBelongsToQuery = planBelongs, QueryStoreState = state, ExistingPlanGuide = guide,
            ExistingPlanGuideDatabase = guideDb, ExistingPlanGuideHints = guideHints, ExistingPlanGuideHintsRead = guideRead,
            ExistingPlanGuideDisabled = guideDisabled, ExistingQueryStoreHint = hint, Runs = runs, WaitSplitAvailable = split, Waits = waits,
        };
    }

    // ── Pure part: diagnose, parse, render (tested without a server) ─────────

    /// <summary>Ties between wait categories break in this order (R2-1 item 6); any other category comes after
    /// them, by name.</summary>
    internal static readonly string[] WaitTieOrder = { "Network IO", "Lock", "Buffer IO", "CPU" };

    /// <summary>
    /// The verdict from the reused 1a/1b rows (I-4), re-designed in fix round 2 (R2-1; brief section "Fix round 2").
    /// Over the CANCELLED (Aborted) runs: D = their duration, C = their CPU time (1a's avg_cpu_ms, Query Store's
    /// microseconds converted in the SQL), W = their wait ms per category (1b, SQL Server 2017 and later). The
    /// cancelled share is of ALL runs' duration, counting all three execution types, so failed runs cannot inflate
    /// it; every other share is of D.
    /// <list type="number">
    /// <item>Branch 3: share &lt; <see cref="CancelledShareThreshold"/> -> <see cref="CancelVerdict.CancelsDoNotDominate"/>, fix offered.</item>
    /// <item>Branch 2: share at or over it (or undefined because every run recorded 0 ms) and D &lt;
    /// <see cref="CancelledDurationFloor"/> -> <see cref="CancelVerdict.TooLittleCancelledTime"/>, no fix.</item>
    /// <item>Branch 4, in this order: C/D, then Network IO, then Lock, then (C + Buffer IO)/D, each against
    /// <see cref="ExplainedShare"/>; else <see cref="CancelVerdict.CannotTell"/>.</item>
    /// <item>Branch 5, before 2017: C/D, else <see cref="CancelVerdict.CannotTell"/>. Never app-side without the split.</item>
    /// </list>
    /// Guarded by HintOverrideScriptServiceTests (the R2_1 tests).
    /// </summary>
    public static CancelDiagnosis Diagnose(IReadOnlyList<RunRow> runs, bool waitSplitAvailable, IReadOnlyList<WaitRow> waits)
    {
        static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var regular = runs.Where(r => Is(r.ExecutionType, "Regular")).ToList();
        var aborted = runs.Where(r => Is(r.ExecutionType, "Aborted")).ToList();
        var failed = runs.Where(r => Is(r.ExecutionType, "Exception")).ToList();

        long okRuns = regular.Sum(r => r.Runs), abRuns = aborted.Sum(r => r.Runs), exRuns = failed.Sum(r => r.Runs);
        double okMs = regular.Sum(r => r.Runs * r.AvgDurationMs);
        double abMs = aborted.Sum(r => r.Runs * r.AvgDurationMs);
        double abCpuMs = aborted.Sum(r => r.Runs * r.AvgCpuMs);
        double allMs = runs.Sum(r => r.Runs * r.AvgDurationMs);
        // With no cancelled run the share is 0 even when no time was recorded; with cancelled runs and no recorded
        // time it is undefined (null), and branch 2 takes it: D is 0, so there is too little time to judge.
        double? share = allMs > 0 ? abMs / allMs : abRuns == 0 ? 0 : null;
        double? completedShare = allMs > 0 ? okMs / allMs : null;

        var abortedWaits = waits
            .Where(w => Is(w.ExecutionType, "Aborted"))
            .GroupBy(w => w.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Category: g.Key, Ms: g.Sum(w => w.WaitMs)))
            .ToList();
        double WaitMs(string category) => abortedWaits.Where(w => Is(w.Category, category)).Sum(w => w.Ms);
        static int TieRank(string category)
        {
            var i = Array.FindIndex(WaitTieOrder, c => string.Equals(c, category, StringComparison.OrdinalIgnoreCase));
            return i < 0 ? WaitTieOrder.Length : i;
        }
        string? mainWait = abortedWaits
            .Where(w => w.Ms > 0)
            .OrderByDescending(w => w.Ms)
            .ThenBy(w => TieRank(w.Category))
            .ThenBy(w => w.Category, StringComparer.OrdinalIgnoreCase)
            .Select(w => w.Category)
            .FirstOrDefault();

        double? Of(double ms) => abMs > 0 ? ms / abMs : null;
        double? cpuShare = Of(abCpuMs);
        double? networkShare = waitSplitAvailable ? Of(WaitMs("Network IO")) : null;
        double? lockShare = waitSplitAvailable ? Of(WaitMs("Lock")) : null;
        double? bufferShare = waitSplitAvailable ? Of(WaitMs("Buffer IO")) : null;
        double? cpuAndBufferShare = waitSplitAvailable ? Of(abCpuMs + WaitMs("Buffer IO")) : null;
        double? unexplained = waitSplitAvailable && abMs > 0
            ? Math.Max(0, abMs - abCpuMs - abortedWaits.Sum(w => w.Ms)) / abMs
            : null;

        CancelVerdict verdict;
        if (okRuns + abRuns + exRuns == 0)
            verdict = CancelVerdict.NoRuns;
        else if (share is not null && share < CancelledShareThreshold)
            verdict = CancelVerdict.CancelsDoNotDominate;
        else if (abMs < CancelledDurationFloor.TotalMilliseconds)
            verdict = CancelVerdict.TooLittleCancelledTime;
        else if (cpuShare >= ExplainedShare)
            verdict = CancelVerdict.BusyOnServer;
        else if (!waitSplitAvailable)
            verdict = CancelVerdict.CannotTell;
        else if (networkShare >= ExplainedShare)
            verdict = CancelVerdict.AppHeldResults;
        else if (lockShare >= ExplainedShare)
            verdict = CancelVerdict.Blocking;
        else if (cpuAndBufferShare >= ExplainedShare)
            verdict = CancelVerdict.RealWork;
        else
            verdict = CancelVerdict.CannotTell;

        return new CancelDiagnosis(
            okRuns, okRuns > 0 ? okMs / okRuns : null,
            abRuns, abRuns > 0 ? abMs / abRuns : null,
            exRuns, share, completedShare, TimeSpan.FromMilliseconds(abMs), waitSplitAvailable,
            cpuShare, networkShare, lockShare, bufferShare, cpuAndBufferShare, unexplained, mainWait, verdict);
    }

    /// <summary>What the statement's OPTION clause holds, read from the ScriptDom syntax tree.</summary>
    public enum OptionClause { OnlyFast, NoOptionClause, NoFastHint, OtherHints, Unreadable }

    /// <summary>
    /// Parses a Query Store statement text with ScriptDom and reports its OPTION clause (H3). A parameterised
    /// statement is stored as "(@p int)SELECT ...": <see cref="SplitParameterList"/> removes that declaration list
    /// first. Anything that does not parse as exactly one statement is <see cref="OptionClause.Unreadable"/>, and the
    /// generator refuses it (I-5).
    /// </summary>
    public static OptionClause ReadOptionClause(string? queryText, out long fastRows)
    {
        fastRows = 0;
        if (ParseOneStatement(queryText) is not { } statement) return OptionClause.Unreadable;

        var hints = statement.OptimizerHints;
        if (hints.Count == 0) return OptionClause.NoOptionClause;
        if (!hints.Any(h => h.HintKind == OptimizerHintKind.Fast)) return OptionClause.NoFastHint;
        if (hints.Count == 1 && hints[0] is LiteralOptimizerHint { Value: IntegerLiteral n }
            && long.TryParse(n.Value, NumberStyles.None, CultureInfo.InvariantCulture, out fastRows))
            return OptionClause.OnlyFast;
        fastRows = 0;
        return OptionClause.OtherHints;
    }

    /// <summary>
    /// THE statement parser of this class (and of ObjectFixComposer's hint reading, lane
    /// sqltriage-fix-text-for-named-objects: one parser, never a second). Removes Query Store's parameter list, parses
    /// with <see cref="TSql160Parser"/>, and returns the statement only when the text is exactly ONE statement with an
    /// OPTION clause slot (SELECT, INSERT, UPDATE, DELETE, MERGE); anything else is null.
    /// </summary>
    private static StatementWithCtesAndXmlNamespaces? ParseOneStatement(string? queryText)
    {
        if (string.IsNullOrWhiteSpace(queryText)) return null;
        var statementText = SplitParameterList(queryText, out _);
        if (statementText is null) return null;

        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(statementText), out var errors);
        if (errors.Count > 0 || fragment is not TSqlScript script) return null;
        var statements = script.Batches.SelectMany(b => b.Statements).ToList();
        return statements.Count == 1 ? statements[0] as StatementWithCtesAndXmlNamespaces : null;
    }

    /// <summary>What a statement's text says about a memory-grant hint.</summary>
    public enum GrantHintRead { Found, NotFound, Unreadable }

    /// <summary>
    /// Reads <c>MAX_GRANT_PERCENT</c> (<paramref name="max"/> true) or <c>MIN_GRANT_PERCENT</c> from the statement's
    /// OPTION clause with the same parser as <see cref="ReadOptionClause"/>. The value is a percent (0.0-100.0; the
    /// parser gives an IntegerLiteral or a NumericLiteral). A hint applied by Query Store hints or a plan guide is NOT in
    /// the text, so <see cref="GrantHintRead.NotFound"/> means "no hint in the statement text", never "the query has no hint".
    /// </summary>
    public static GrantHintRead ReadGrantPercentHint(string? queryText, bool max, out decimal? percent)
    {
        percent = null;
        if (ParseOneStatement(queryText) is not { } statement) return GrantHintRead.Unreadable;
        var kind = max ? OptimizerHintKind.MaxGrantPercent : OptimizerHintKind.MinGrantPercent;
        var hint = statement.OptimizerHints.FirstOrDefault(h => h.HintKind == kind);
        if (hint is null) return GrantHintRead.NotFound;
        if (hint is LiteralOptimizerHint { Value: Literal lit } && lit.LiteralType is LiteralType.Integer or LiteralType.Numeric
            && decimal.TryParse(lit.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
        {
            percent = v;
            return GrantHintRead.Found;
        }
        return GrantHintRead.Unreadable;
    }

    /// <summary>
    /// Splits Query Store's "(@p int, @q decimal(9,2))SELECT ..." form into the statement and its parameter list
    /// (the form PROVED on 14.0.2130.4 in the meta evidence fast-n-override-2026-09-29,
    /// probe-2017/fast10-override-test-2017.out:16). Text that does not start with "(@" is returned whole. The split
    /// point is found by counting parentheses in the declaration list, which holds only names and type names; if
    /// the count never closes the method returns null and the caller refuses. The statement itself is then read by
    /// the parser, never by characters.
    /// </summary>
    public static string? SplitParameterList(string queryText, out string? parameterList)
    {
        parameterList = null;
        var lead = queryText.Length - queryText.TrimStart().Length;
        if (!queryText.AsSpan(lead).StartsWith("(@", StringComparison.Ordinal)) return queryText;
        var depth = 0;
        for (var i = lead; i < queryText.Length; i++)
        {
            if (queryText[i] == '(') depth++;
            else if (queryText[i] == ')' && --depth == 0)
            {
                parameterList = queryText.Substring(lead + 1, i - lead - 1);
                return queryText.Substring(i + 1);
            }
        }
        return null;
    }

    /// <summary>The route a server takes: Query Store hints on SQL Server 2022+ and on Azure SQL (Database and
    /// Managed Instance); a plan guide on 2016-2019.</summary>
    public static ScriptRoute RouteFor(int productMajor, int engineEdition) =>
        engineEdition is 5 or 8 || productMajor >= 16 ? ScriptRoute.QueryStoreHint
        : productMajor >= 13 ? ScriptRoute.PlanGuide
        : ScriptRoute.None;

    /// <summary>I-9: the guide a Query Store plan says compiled it (StmtSimple PlanGuideName and PlanGuideDB), read
    /// through <see cref="ExecutionPlanParser.Parse"/>, the same parse the plan viewer's banner uses. Nulls when the
    /// plan names no guide or does not parse.</summary>
    public static (string? Name, string? Database) ExistingGuideInPlanXml(string? planXml)
    {
        if (string.IsNullOrWhiteSpace(planXml)) return (null, null);
        var signals = ExecutionPlanParser.Parse(planXml).StatementSignals;
        return (signals?.PlanGuideName, signals?.PlanGuideDb);
    }

    /// <summary>Hints longer than this are cut in the refusal, with the full length stated.</summary>
    internal const int GuideHintsShown = 300;

    /// <summary>
    /// I-9: the refusal when a plan guide already applies, naming it, its database, its state and its hints; null when
    /// none was found. <see cref="Render"/> calls it before every other refusal and before the verdict decides
    /// anything, so a guide always wins. Guarded by
    /// HintOverrideScriptServiceTests.FX1_a_guide_named_in_the_plan_xml_refuses_every_route_and_verdict_and_names_the_guide_and_its_hints.
    /// </summary>
    internal static string? ExistingGuideRefusal(HintOverrideFacts f, ScriptRoute route)
    {
        if (f.ExistingPlanGuide is null) return null;
        // R2-5: a disabled guide does not apply while it is disabled, so it is named as disabled.
        var disabled = f.ExistingPlanGuideHintsRead && f.ExistingPlanGuideDisabled == true;
        var sb = new StringBuilder(disabled
            ? $"A disabled plan guide matches this statement: {f.ExistingPlanGuide}"
            : $"A plan guide already applies to this statement: {f.ExistingPlanGuide}");
        sb.Append(f.ExistingPlanGuideDatabase is null ? "." : $", in database {f.ExistingPlanGuideDatabase}.");
        if (!f.ExistingPlanGuideHintsRead)
        {
            sb.Append($" SQLTriage could not read its hints: sys.plan_guides in database {f.Database} lists no guide by that name.");
        }
        else
        {
            if (disabled) sb.Append(" It does not apply while it is disabled.");
            var hints = f.ExistingPlanGuideHints;
            if (hints is null)
                sb.Append(" Its hints: none. It compiles the statement without its OPTION clause.");
            else if (hints.TrimStart().StartsWith("<ShowPlanXML", StringComparison.OrdinalIgnoreCase))
                sb.Append(" Its hints are a whole plan (USE PLAN). It forces one fixed plan.");
            else if (hints.Length > GuideHintsShown)
                sb.Append($" Its hints, the first {GuideHintsShown} of {hints.Length} characters: {hints[..GuideHintsShown]}");
            else
                sb.Append($" Its hints: {hints}");
        }
        // R2-5: the Query Store route would add a Query Store hint, not a second guide, so it gives its own reason.
        sb.Append(route == ScriptRoute.QueryStoreHint
            ? " This script would add a Query Store hint, and a Query Store hint on a statement that a plan guide covers has not been tested. No script is offered. Review the existing guide first."
            : " SQL Server accepts a second guide on the same statement without an error, and which guide it then uses has not been tested. No script is offered. Review the existing guide first.");
        return sb.ToString();
    }

    public static string FinalGuideName(long queryId) => GuideNamePrefix + "nofast_q" + queryId.ToString(CultureInfo.InvariantCulture);
    public static string TempGuideName(long queryId) => GuideNamePrefix + "tmp_q" + queryId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Renders the verdict and, when allowed, the script. Pure: every input is in <paramref name="facts"/>.</summary>
    public static HintOverrideResult Render(HintOverrideFacts facts, DateTime? generatedUtc = null)
    {
        var at = generatedUtc ?? DateTime.UtcNow;
        var q = facts.QueryId.ToString(CultureInfo.InvariantCulture);
        var p = facts.PlanId.ToString(CultureInfo.InvariantCulture);
        var fileName = $"sqlt-hint-override-q{q}.sql";

        if (HasControlCharacter(facts.Database))
            return Refused("The database name holds a control character, such as a line break, so SQLTriage will not write it into a script.") with { FileName = fileName };

        var route = RouteFor(facts.ProductMajor, facts.EngineEdition);
        if (route == ScriptRoute.None)
            return Refused("Query Store needs SQL Server 2016 or later, so this server has nothing to read.") with { FileName = fileName };
        if (facts.QueryText is null)
            return Refused($"Query Store in database {facts.Database} has no query {q}. Check the database: a plan guide lives in the database the query runs in.") with { FileName = fileName };
        if (!facts.PlanBelongsToQuery)
            return Refused($"Plan {p} is not a plan of query {q} in database {facts.Database}.") with { FileName = fileName };

        var diagnosis = Diagnose(facts.Runs, facts.WaitSplitAvailable, facts.Waits);
        var verdictText = VerdictText(diagnosis, q);
        var guideRefusal = ExistingGuideRefusal(facts, route);
        if (guideRefusal is not null)
            return new HintOverrideResult(diagnosis, verdictText, guideRefusal, null, ScriptRoute.None) { FileName = fileName };
        if (diagnosis.Verdict == CancelVerdict.NoRuns)
            return new HintOverrideResult(diagnosis, verdictText, "There is nothing to judge yet, so no script is offered.", null, ScriptRoute.None) { FileName = fileName };

        var clause = ReadOptionClause(facts.QueryText, out var fastRows);
        string? clauseRefusal = clause switch
        {
            OptionClause.Unreadable => "SQLTriage could not read this statement's text, so it cannot tell which hints it carries. No script is offered.",
            OptionClause.NoOptionClause => "This query has no OPTION clause, so there is no FAST n hint to remove.",
            OptionClause.NoFastHint => "This query's OPTION clause has no FAST n hint, so there is nothing for this script to remove.",
            OptionClause.OtherHints => "This query has other hints besides FAST n. A plan guide or a Query Store hint replaces the whole OPTION clause, and restating the other hints is not supported yet. No script is offered.",
            _ => null,
        };
        if (clauseRefusal is not null)
            return new HintOverrideResult(diagnosis, verdictText, clauseRefusal, null, ScriptRoute.None) { FileName = fileName };

        if (!diagnosis.FixOffered)
            return new HintOverrideResult(diagnosis, verdictText, null,
                BuildScript(facts, diagnosis, verdictText, fastRows, route, at, includeFix: false), ScriptRoute.None) { FileName = fileName };

        string? routeRefusal = null;
        if (!string.Equals(facts.ParameterizationType, "User", StringComparison.OrdinalIgnoreCase))
            routeRefusal = $"This statement is not parameterised by the app (Query Store parameterization: {facts.ParameterizationType ?? "unknown"}). "
                + (route == ScriptRoute.QueryStoreHint
                    ? "This script sets Query Store hints only on statements the app parameterises. No script is offered."
                    : "A literal statement needs a template guide first, and this script does not build one. No script is offered.");
        else if (facts.ObjectId != 0)
            routeRefusal = "This statement runs inside a stored procedure or other module. This script covers statements the app sends directly, so no script is offered.";
        else if (route == ScriptRoute.QueryStoreHint && !string.Equals(facts.QueryStoreState, "READ_WRITE", StringComparison.OrdinalIgnoreCase))
            routeRefusal = $"Query Store in database {facts.Database} is {facts.QueryStoreState ?? "off"}. A Query Store hint needs it READ_WRITE, so no script is offered.";
        else if (route == ScriptRoute.QueryStoreHint && facts.ExistingQueryStoreHint)
            routeRefusal = $"Query {q} already has a Query Store hint. A new hint replaces it, so no script is offered. Review the existing hint first.";
        if (routeRefusal is not null)
            return new HintOverrideResult(diagnosis, verdictText, routeRefusal, null, ScriptRoute.None) { FileName = fileName };

        // R2-1 item 7: the "fix is offered" sentence is added here and nowhere else, on the one path that returns a
        // fix section, so a refusal can never sit beside a verdict that promises a fix.
        var fixVerdictText = verdictText + " " + FixSentence(diagnosis.Verdict);
        return new HintOverrideResult(diagnosis, fixVerdictText, null,
            BuildScript(facts, diagnosis, fixVerdictText, fastRows, route, at, includeFix: true), route) { FileName = fileName };
    }

    /// <summary>R2-6: a database name with a control character (CR, LF, tab, NUL...) or a Unicode line or paragraph
    /// separator could end a line of the script and break out of its USE brackets once sqlcmd or SSMS splits the
    /// batches, which the brackets do not stop. Such a name is refused before anything is rendered.</summary>
    internal static bool HasControlCharacter(string? name) =>
        name is not null && name.Any(c => char.IsControl(c)
            || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    private static HintOverrideResult Refused(string why) =>
        new(null, "No verdict: the diagnose did not run.", why, null, ScriptRoute.None);

    /// <summary>
    /// R2-1 item 6: a measured share as a percentage cut (never rounded up) to one decimal. The result never exceeds
    /// the share, and it reads 50.0 only when the share is at least 0.50, so a printed number never crosses the
    /// threshold its own sentence cites. The two corrections undo floating-point error in the multiplication
    /// (0.29 * 1000 is 289.99999999999997); t / 1000 is exact for the thresholds, so the comparison is too.
    /// </summary>
    internal static double TruncatedPercent(double share)
    {
        var t = Math.Floor(share * 1000);
        if (t / 1000 > share) t -= 1;
        else if ((t + 1) / 1000 <= share) t += 1;
        return t / 10;
    }

    /// <summary>R2-1 item 6 for a duration: milliseconds cut (never rounded up) to tenths of a unit.</summary>
    internal static double TruncatedTenths(double ms, double msPerUnit)
    {
        var tenth = msPerUnit / 10;
        var t = Math.Floor(ms / tenth);
        if (t * tenth > ms) t -= 1;
        else if ((t + 1) * tenth <= ms) t += 1;
        return t / 10;
    }

    /// <summary>A fraction printed as a percentage with one decimal, truncated.</summary>
    internal static string Pct(double? share) =>
        share is null ? "n/a" : TruncatedPercent(share.Value).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string Hours(TimeSpan t) =>
        TruncatedTenths(t.TotalMilliseconds, 3_600_000).ToString("0.0", CultureInfo.InvariantCulture) + " h";

    private static string Minutes(TimeSpan t) =>
        TruncatedTenths(t.TotalMilliseconds, 60_000).ToString("0.0", CultureInfo.InvariantCulture) + " min";

    /// <summary>
    /// The verdict, in words the reader can act on (R2-1). It never says a fix is offered: that sentence
    /// (<see cref="FixSentence"/>) is added by <see cref="Render"/> only to a result that carries a fix section
    /// (R2-1 item 7). Named thresholds: <see cref="CancelledShareThreshold"/>, <see cref="CancelledDurationFloor"/>
    /// and <see cref="ExplainedShare"/>.
    /// </summary>
    public static string VerdictText(CancelDiagnosis d, string queryId)
    {
        var share = Pct(d.CancelledShare);
        var total = Hours(d.CancelledTotal);
        var floor = CancelledDurationFloor.TotalHours.ToString("0", CultureInfo.InvariantCulture);
        var cpu = Pct(d.CpuShare);
        var shareSentence = $"Cancelled runs are {share} of this query's time ({total}).";
        return d.Verdict switch
        {
            CancelVerdict.NoRuns =>
                $"Query Store holds no runs for query {queryId}. Let the app run the query, then build the script again.",
            CancelVerdict.CancelsDoNotDominate =>
                $"Cancelled runs are {share} of this query's time; "
                + (d.CompletedShare > 0.5 ? "the completed runs carry most of it."
                   : d.CompletedShare is null ? "Query Store recorded no time for its runs."
                   : $"completed runs are {Pct(d.CompletedShare)} of it and failed runs the rest."),
            CancelVerdict.TooLittleCancelledTime =>
                $"Too little cancelled time to judge ({Minutes(d.CancelledTotal)}). "
                + (d.CancelledShare is null ? "Query Store recorded no time for this query's runs, " : $"Cancelled runs are {share} of this query's time, ")
                + $"and this script weighs cancels only once they add up to {floor} h. No fix is offered.",
            CancelVerdict.BusyOnServer =>
                $"Worth trying. {shareSentence} The cancelled runs were busy on the server (CPU {cpu} of their time). "
                + "They do real work and time out, which is where the FAST n plan loses.",
            CancelVerdict.AppHeldResults =>
                $"Do not apply. {shareSentence} Network IO is {Pct(d.NetworkIoShare)} of their time, and CPU {cpu}. "
                + "The app read a few rows, held the result open, then cancelled. The server is not slow here. FAST n is doing its job, and removing it can make the first page slower. "
                + "The fix is in the app: read the rows it needs and close the result.",
            CancelVerdict.Blocking =>
                $"Blocking, not the plan. {shareSentence} Lock waits are {Pct(d.LockShare)} of their time. "
                + "Removing FAST n will not help. Find the session that holds the locks.",
            CancelVerdict.RealWork =>
                $"Worth trying. {shareSentence} CPU and Buffer IO together are {Pct(d.CpuAndBufferIoShare)} of their time. "
                + "The runs do real work and time out, which is where the FAST n plan loses.",
            CancelVerdict.CannotTell when d.WaitSplitAvailable =>
                $"Cannot tell from Query Store (CPU {cpu}, Network IO {Pct(d.NetworkIoShare)}, Lock {Pct(d.LockShare)}, unexplained {Pct(d.UnexplainedShare)}). "
                + $"{shareSentence} No fix is offered.",
            CancelVerdict.CannotTell =>
                $"Cannot tell from Query Store (CPU {cpu}). {shareSentence} SQL Server before 2017 does not record their waits, "
                + "so SQLTriage cannot tell whether the app or the server caused the cancels. No fix is offered.",
            _ => "No verdict.",
        };
    }

    /// <summary>R2-1 item 7: the sentence that says the fix is offered. <see cref="Render"/> appends it only on the
    /// path that returns a fix section.</summary>
    internal static string FixSentence(CancelVerdict verdict) => verdict == CancelVerdict.CancelsDoNotDominate
        ? "The fix is offered and judged on the completed runs: section 3 checks that they got faster."
        : "The fix is offered: section 3 checks that completed runs got faster and the cancelled share fell.";

    private static string CommentSafe(string s) =>
        s.Replace("*/", "* /", StringComparison.Ordinal).Replace("/*", "/ *", StringComparison.Ordinal)
         .Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Bracket(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Ms(double? ms) => ms is null ? "n/a" : ms.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ms";

    private static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    private static string BuildScript(HintOverrideFacts f, CancelDiagnosis d, string verdictText, long fastRows,
        ScriptRoute route, DateTime at, bool includeFix)
    {
        var q = f.QueryId.ToString(CultureInfo.InvariantCulture);
        var p = f.PlanId.ToString(CultureInfo.InvariantCulture);
        var n = fastRows.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();

        sb.AppendLine($"/* SQLTriage: cancel the hard-coded OPTION (FAST {n}) on Query Store query {q} (plan {p}).");
        sb.AppendLine($"   Server {CommentSafe(f.ServerName)}, database {CommentSafe(f.Database)}. Generated {at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.");
        sb.AppendLine("   SQLTriage never runs this script. Read it, then run each section on its own, in the database the app connects to.");
        sb.AppendLine("   In sqlcmd pass -I, or the XML reads in sections 2 and 3 fail with Msg 1934 (section 2 then stops and changes nothing).");
        sb.AppendLine();
        sb.AppendLine("   VERDICT (from the section 1 numbers, read by SQLTriage when it built this script):");
        foreach (var line in Wrap(CommentSafe(verdictText), 100)) sb.AppendLine("   " + line);
        sb.AppendLine($"   Completed runs: {d.CompletedRuns}, average {Ms(d.CompletedAvgMs)}. Cancelled runs: {d.CancelledRuns}, average {Ms(d.CancelledAvgMs)}. Failed runs: {d.FailedRuns}.");
        if (includeFix)
        {
            sb.AppendLine();
            sb.AppendLine("   FAST n makes SQL Server pick a plan that returns the first rows quickly, for paging screens. Removing it can make");
            sb.AppendLine("   the first page SLOWER. Section 3 compares completed-run time AND the cancelled share, never total duration alone.");
            if (route == ScriptRoute.PlanGuide)
            {
                sb.AppendLine("   Route: SQL Server 2016-2019. A plan guide with @hints = NULL makes SQL Server compile the statement WITHOUT its");
                sb.AppendLine($"   OPTION clause. SQLTriage checked that the clause is exactly OPTION (FAST {n}), so no other hint is lost.");
                sb.AppendLine("   Known gap: if the app sends this query through API server cursors (sp_cursorprepexec), the guide does not apply.");
                sb.AppendLine("   Query Store does not show that, so SQLTriage cannot check it.");
            }
            else
            {
                sb.AppendLine("   Route: SQL Server 2022 or Azure SQL. A Query Store hint REPLACES the statement's whole OPTION clause. SQLTriage");
                sb.AppendLine($"   checked that the clause is exactly OPTION (FAST {n}). The hint USE HINT('DISABLE_OPTIMIZER_ROWGOAL') turns off");
                sb.AppendLine("   EVERY row goal in the statement: TOP, EXISTS and IN as well as FAST n.");
            }
        }
        sb.AppendLine("*/");
        if (f.EngineEdition == 5)
            sb.AppendLine($"-- Azure SQL Database: connect to database {CommentSafe(f.Database)} before you run each section (USE cannot switch database there).");
        else
            sb.AppendLine($"USE {Bracket(f.Database)};");
        sb.AppendLine("GO");
        sb.AppendLine();

        // ── 1. DIAGNOSE: the reused client-script SQL, read-only ──
        sb.AppendLine("/* ============ 1. DIAGNOSE (read-only). Run this BEFORE changing anything. ============ */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine($"DECLARE @query_id bigint = {q};");
        sb.AppendLine();
        sb.AppendLine("-- 1a. Completed (Regular) vs client-cancelled (Aborted) vs failed (Exception) runs. Durations in ms.");
        sb.AppendLine(RunsSql.Trim());
        sb.AppendLine();
        if (f.WaitSplitAvailable)
        {
            sb.AppendLine("-- 1b. Where the time went, split the same way. Waits in ms.");
            sb.AppendLine(WaitsSql.Trim());
        }
        else
        {
            sb.AppendLine("-- 1b. The wait split needs sys.query_store_wait_stats, which SQL Server has from 2017. This server has no such view.");
        }
        sb.AppendLine("GO");
        sb.AppendLine();

        if (!includeFix)
        {
            sb.AppendLine("/* ============ 2. FIX: NOT OFFERED ============");
            foreach (var line in Wrap(CommentSafe(verdictText), 100)) sb.AppendLine("   " + line);
            sb.AppendLine("   This script has no fix, verify or undo section, and changes nothing. */");
            return sb.ToString();
        }

        if (route == ScriptRoute.PlanGuide)
            AppendPlanGuideSections(sb, f, n);
        else
            AppendQueryStoreHintSections(sb, f);
        return sb.ToString();
    }

    /// <summary>I-2: every verify section joins the plan cache to Query Store by query_plan_hash, never by
    /// query_hash, which changes when the hint is stripped (F5). Both routes use this one join. Guarded by
    /// HintOverrideScriptServiceTests.G2_verify_matches_the_plan_cache_by_query_plan_hash_and_never_by_query_hash.</summary>
    private const string PlanCacheByPlanHash = "JOIN sys.dm_exec_query_stats qs ON qs.query_plan_hash = p.query_plan_hash";

    /// <summary>I-2, fix section: the plan cache matched to Query Store by statement_sql_handle (aliases q, qt), never
    /// by query_hash. PROVED on SQL Server 2025 17.0.1135.8 (meta
    /// <c>evidence/fast-n-override-2026-09-29/stmt-handle-proof-2026-09-30/stmt-handle-proof.AG2.out</c>): after a guide
    /// with @hints = NULL, this join finds the guided plan and the query_hash join finds 0 rows. On SQL Server 2017
    /// 14.0.2130.4 the join is PROVED at run time, read-only, by the lane's gate: 4 of 294 Query Store queries in
    /// SQLTriagePerfDemo on OLD2017 matched plan-cache rows (meta
    /// <c>evidence/hint-override-2026-09-29/gate/live/extra-OLD2017.out</c>). Guarded by
    /// HintOverrideScriptServiceTests.G2b_no_fix_or_verify_section_references_query_hash_and_the_fix_matches_the_cache_by_statement_sql_handle.</summary>
    private const string PlanCacheByStatementHandle = "JOIN sys.dm_exec_query_stats qs ON qs.statement_sql_handle = qt.statement_sql_handle";

    /// <summary>
    /// I-10 (fix round 2, R2-2): sys.dm_exec_query_stats is instance-wide, so every read of it in a fix or verify section
    /// also applies <see cref="PlanAttributesApply"/> and filters on <see cref="ThisDatabaseOnly"/>. Without it the fix
    /// could find another database's plan and hand its handle to sp_create_plan_guide_from_handle and DBCC
    /// FREEPROCCACHE (the verifier found 42 of 42 such rows in one NEW2022 database: meta
    /// <c>evidence/hint-override-2026-09-29/verify/xdb.NEW2022.S5TestDB.out</c>). Guarded by
    /// HintOverrideScriptServiceTests.R2_2_every_plan_cache_read_in_a_fix_or_verify_section_is_limited_to_this_database.
    /// </summary>
    private const string PlanAttributesApply = "CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) pa";

    /// <summary>See <see cref="PlanAttributesApply"/>.</summary>
    private const string ThisDatabaseOnly = "pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()";

    private const string PlanGuideNameXPath =
        "'declare namespace s=\"http://schemas.microsoft.com/sqlserver/2004/07/showplan\"; (//s:StmtSimple/@PlanGuideName)[1]'";

    /// <summary>
    /// I-9, inside every fix section and before anything else in it: stop if a plan guide already applies. Three reads,
    /// in this order: sys.plan_guides by statement text (<see cref="GuideTextMatch"/>, before any plan-cache
    /// reference), the guide named in the Query Store plan XML (the given plan and the most recent one), and the guide
    /// named in the cached plan (<see cref="PlanCacheByStatementHandle"/>). The reads sit in TRY/CATCH and a failed read
    /// stops the section too, so a Msg 1934 (sqlcmd without -I) cannot let it carry on. Which of two guides SQL Server
    /// uses is UNTESTED. Guarded by HintOverrideScriptServiceTests.G6_every_fix_section_stops_itself_first_when_a_plan_guide_already_applies.
    /// </summary>
    private static void AppendExistingGuideCheck(StringBuilder sb)
    {
        sb.AppendLine("-- Stop first if a plan guide already applies. SQL Server accepts a second guide on the same statement without an");
        sb.AppendLine("-- error, and which one it then uses has not been tested. A read that fails stops this section too.");
        sb.AppendLine("DECLARE @existing_guide sysname, @check_error nvarchar(2048);");
        sb.AppendLine("BEGIN TRY");
        sb.AppendLine("    SELECT TOP (1) @existing_guide = pg.name");
        sb.AppendLine("    FROM sys.query_store_query q");
        sb.AppendLine("    JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id");
        sb.AppendLine("    JOIN sys.plan_guides pg ON " + GuideTextMatch);
        sb.AppendLine("    WHERE q.query_id = @query_id");
        sb.AppendLine("    ORDER BY pg.plan_guide_id;");
        sb.AppendLine();
        sb.AppendLine("    IF @existing_guide IS NULL");
        sb.AppendLine("        SELECT TOP (1) @existing_guide = g.name");
        sb.AppendLine("        FROM (SELECT px.plan_xml.value(" + PlanGuideNameXPath + ", 'sysname') AS name, p.last_execution_time");
        sb.AppendLine("              FROM sys.query_store_plan p");
        sb.AppendLine("              CROSS APPLY (SELECT TRY_CAST(p.query_plan AS xml) AS plan_xml) px");
        sb.AppendLine("              WHERE p.query_id = @query_id");
        sb.AppendLine("                AND (p.plan_id = @plan_id");
        sb.AppendLine("                     OR p.plan_id = (SELECT TOP (1) p2.plan_id FROM sys.query_store_plan p2 WHERE p2.query_id = @query_id ORDER BY p2.last_execution_time DESC))) g");
        sb.AppendLine("        WHERE g.name IS NOT NULL");
        sb.AppendLine("        ORDER BY g.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine("    IF @existing_guide IS NULL");
        sb.AppendLine("        SELECT TOP (1) @existing_guide = g.name");
        sb.AppendLine("        FROM (SELECT qp.query_plan.value(" + PlanGuideNameXPath + ", 'sysname') AS name, qs.last_execution_time");
        sb.AppendLine("              FROM sys.query_store_query q");
        sb.AppendLine("              JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id");
        sb.AppendLine("              " + PlanCacheByStatementHandle);
        sb.AppendLine("              " + PlanAttributesApply);
        sb.AppendLine("              CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) qp");
        sb.AppendLine("              WHERE q.query_id = @query_id AND " + ThisDatabaseOnly + ") g");
        sb.AppendLine("        WHERE g.name IS NOT NULL");
        sb.AppendLine("        ORDER BY g.last_execution_time DESC;");
        sb.AppendLine("END TRY");
        sb.AppendLine("BEGIN CATCH");
        sb.AppendLine("    SET @check_error = ERROR_MESSAGE();");
        sb.AppendLine("END CATCH");
        sb.AppendLine("IF @check_error IS NOT NULL");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    RAISERROR(N'The check for an existing plan guide failed, so this section stopped. Nothing was changed. The error: %s', 16, 1, @check_error);");
        sb.AppendLine("    RETURN;");
        sb.AppendLine("END");
        sb.AppendLine("IF @existing_guide IS NOT NULL");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    RAISERROR(N'Plan guide %s already applies to this statement, so this section stopped. Nothing was changed. Review that guide first.', 16, 1, @existing_guide);");
        sb.AppendLine("    RETURN;");
        sb.AppendLine("END");
        sb.AppendLine();
    }

    private const string PerPlanSplitSql = @"-- 3c. Before and after, per plan: completed-run time AND the cancelled share (never total duration alone).
SELECT p.plan_id,
       SUM(CASE WHEN rs.execution_type_desc = N'Regular' THEN rs.count_executions ELSE 0 END) AS completed_runs,
       CAST(SUM(CASE WHEN rs.execution_type_desc = N'Regular' THEN rs.avg_duration * rs.count_executions ELSE 0 END)
            / NULLIF(SUM(CASE WHEN rs.execution_type_desc = N'Regular' THEN rs.count_executions ELSE 0 END), 0) / 1000.0 AS decimal(18,1)) AS completed_avg_ms,
       SUM(CASE WHEN rs.execution_type_desc = N'Aborted' THEN rs.count_executions ELSE 0 END) AS cancelled_runs,
       CAST(100.0 * SUM(CASE WHEN rs.execution_type_desc = N'Aborted' THEN rs.avg_duration * rs.count_executions ELSE 0 END)
            / NULLIF(SUM(rs.avg_duration * rs.count_executions), 0) AS decimal(5,1)) AS cancelled_share_pct
FROM sys.query_store_plan p
JOIN sys.query_store_runtime_stats rs ON rs.plan_id = p.plan_id
WHERE p.query_id = @query_id
GROUP BY p.plan_id
ORDER BY p.plan_id;";

    private static void AppendPlanGuideSections(StringBuilder sb, HintOverrideFacts f, string n)
    {
        var q = f.QueryId.ToString(CultureInfo.InvariantCulture);
        var p = f.PlanId.ToString(CultureInfo.InvariantCulture);
        var tmp = TempGuideName(f.QueryId);
        var fin = FinalGuideName(f.QueryId);

        sb.AppendLine("/* ============ 2. FIX: plan guide with @hints = NULL, built from the cached plan so the text matches exactly. ============");
        sb.AppendLine($"   Needs query {q} in the plan cache: run it just after the app has run the query. It stops first if a plan guide");
        sb.AppendLine($"   already applies to the statement. Step A copies the exact statement into a temporary guide {tmp}. That guide");
        sb.AppendLine("   FORCES the current plan, so step B drops it at once. Step C creates the guide that removes the OPTION clause. */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine($"DECLARE @query_id bigint = {q}, @plan_id bigint = {p};");
        sb.AppendLine("DECLARE @ph varbinary(64), @off int, @txt nvarchar(max);");
        sb.AppendLine();
        AppendExistingGuideCheck(sb);
        sb.AppendLine("-- The plan cache matches Query Store by statement_sql_handle. Never by query_hash: a guide that strips the hint changes it.");
        sb.AppendLine("SELECT TOP (1) @ph = qs.plan_handle, @off = qs.statement_start_offset, @txt = st.text");
        sb.AppendLine("FROM sys.query_store_query q");
        sb.AppendLine("JOIN sys.query_store_query_text qt ON qt.query_text_id = q.query_text_id");
        sb.AppendLine(PlanCacheByStatementHandle);
        sb.AppendLine(PlanAttributesApply);
        sb.AppendLine("CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st");
        sb.AppendLine("WHERE q.query_id = @query_id AND " + ThisDatabaseOnly);
        sb.AppendLine("ORDER BY qs.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine("IF @ph IS NULL");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    RAISERROR(N'Query {q} is not in the plan cache right now. Let the app run the query, then rerun this section. Nothing was changed.', 16, 1);");
        sb.AppendLine("    RETURN;");
        sb.AppendLine("END");
        sb.AppendLine($"SELECT @txt AS cached_text_check_it_has_FAST_{n};");
        sb.AppendLine();
        sb.AppendLine("-- Step A: a guide from the handle copies the EXACT text, parameter list and batch.");
        sb.AppendLine($"EXEC sp_create_plan_guide_from_handle @name = N'{tmp}', @plan_handle = @ph, @statement_start_offset = @off;");
        sb.AppendLine();
        sb.AppendLine("DECLARE @stmt nvarchar(max), @params nvarchar(max), @type nvarchar(60), @batch nvarchar(max);");
        sb.AppendLine("SELECT @stmt = query_text, @params = parameters, @type = scope_type_desc, @batch = scope_batch");
        sb.AppendLine($"FROM sys.plan_guides WHERE name = N'{tmp}';");
        sb.AppendLine();
        sb.AppendLine("-- Step B: drop it at once. Its hints are the plan XML: it FORCES the current FAST plan. Never keep it.");
        sb.AppendLine($"EXEC sp_control_plan_guide N'DROP', N'{tmp}';");
        sb.AppendLine();
        sb.AppendLine("IF @type IS NULL OR @type <> N'SQL' OR @params IS NULL");
        sb.AppendLine("BEGIN");
        sb.AppendLine("    RAISERROR(N'The cached statement is not a parameterised statement sent by the app, so this section stopped. The temporary guide was dropped. Nothing was changed.', 16, 1);");
        sb.AppendLine("    RETURN;");
        sb.AppendLine("END");
        sb.AppendLine();
        sb.AppendLine("-- Step C: same exact text, @hints = NULL = compile WITHOUT the app's OPTION clause.");
        sb.AppendLine($"EXEC sp_create_plan_guide @name = N'{fin}', @stmt = @stmt, @type = @type,");
        sb.AppendLine("     @module_or_batch = @batch, @params = @params, @hints = NULL;");
        sb.AppendLine();
        sb.AppendLine("DBCC FREEPROCCACHE (@ph);   -- evicts this ONE plan so the next run compiles under the guide");
        sb.AppendLine($"SELECT name, scope_type_desc, is_disabled FROM sys.plan_guides WHERE name = N'{fin}';");
        sb.AppendLine("GO");
        sb.AppendLine();

        sb.AppendLine("/* ============ 3. VERIFY after the app has run the query again. ============");
        sb.AppendLine($"   3b (the plan cache, what is compiled right now) names the guide in force: expect plan_guide_used = {fin}.");
        sb.AppendLine("   3a may show no new plan id. Query Store keeps one row per plan shape, so an existing plan id can show an older");
        sb.AppendLine($"   guide name, or none. Compare the 3c rows with plan {p}.");
        sb.AppendLine("   Plan-cache rows match by query_plan_hash. Never match on query_hash: stripping the hint changes it. */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine($"DECLARE @query_id bigint = {q};");
        sb.AppendLine();
        sb.AppendLine("-- 3a. From Query Store, by query_id and the guide name in the plan XML.");
        sb.AppendLine("WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')");
        sb.AppendLine("SELECT p.plan_id, p.last_execution_time, p.count_compiles,");
        sb.AppendLine("       px.plan_xml.value('(//StmtSimple/@PlanGuideName)[1]', 'sysname') AS plan_guide_used");
        sb.AppendLine("FROM sys.query_store_plan p");
        sb.AppendLine("CROSS APPLY (SELECT TRY_CAST(p.query_plan AS xml) AS plan_xml) px");
        sb.AppendLine("WHERE p.query_id = @query_id");
        sb.AppendLine("ORDER BY p.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine("-- 3b. From the plan cache (what is compiled right now), by query_plan_hash.");
        sb.AppendLine("WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')");
        sb.AppendLine("SELECT p.plan_id, qs.last_execution_time, qs.execution_count,");
        sb.AppendLine("       qp.query_plan.value('(//StmtSimple/@PlanGuideName)[1]', 'sysname') AS plan_guide_used");
        sb.AppendLine("FROM sys.query_store_plan p");
        sb.AppendLine(PlanCacheByPlanHash);
        sb.AppendLine(PlanAttributesApply);
        sb.AppendLine("CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) qp");
        sb.AppendLine("WHERE p.query_id = @query_id AND " + ThisDatabaseOnly);
        sb.AppendLine("ORDER BY qs.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine(PerPlanSplitSql);
        sb.AppendLine("GO");
        sb.AppendLine();

        AppendUndoHeader(sb);
        sb.AppendLine("IF @run_undo = 1");
        sb.AppendLine($"    EXEC sp_control_plan_guide N'DROP', N'{fin}';");
        sb.AppendLine("ELSE");
        sb.AppendLine($"    PRINT N'Undo not run: @run_undo is 0. Guide {fin} is unchanged.';");
        sb.AppendLine("GO");
    }

    /// <summary>
    /// I-10 (fix round 2, R2-3): section 4 is live code, so a whole-file run (SSMS F5, sqlcmd -i) reaches it. The gate
    /// PROVED that on AG2 before this round: the fix was made and then undone in one run (meta
    /// <c>evidence/hint-override-2026-09-29/gate/live/ag2-wholefile14.out</c>). So every undo EXEC sits under
    /// <c>IF @run_undo = 1</c> and the variable is declared 0 here. Guarded by
    /// HintOverrideScriptServiceTests.R2_3_every_undo_exec_runs_only_when_run_undo_is_set_to_1.
    /// </summary>
    private static void AppendUndoHeader(StringBuilder sb)
    {
        sb.AppendLine("/* ============ 4. UNDO. Set @run_undo = 1 to undo. Running the whole file does NOT undo. ============ */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine("DECLARE @run_undo bit = 0;   -- set to 1, then run this section on its own");
    }

    private static void AppendQueryStoreHintSections(StringBuilder sb, HintOverrideFacts f)
    {
        var q = f.QueryId.ToString(CultureInfo.InvariantCulture);
        var p = f.PlanId.ToString(CultureInfo.InvariantCulture);

        sb.AppendLine("/* ============ 2. FIX: a Query Store hint that turns off the row goal. ============");
        sb.AppendLine("   The hint REPLACES the statement's whole OPTION clause, and it turns off EVERY row goal in the statement:");
        sb.AppendLine("   TOP, EXISTS and IN as well as FAST n. It stops first if a plan guide already applies to the statement. */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine($"DECLARE @query_id bigint = {q}, @plan_id bigint = {p};");
        sb.AppendLine();
        AppendExistingGuideCheck(sb);
        sb.AppendLine($"IF EXISTS (SELECT 1 FROM sys.query_store_query_hints WHERE query_id = {q})");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    RAISERROR(N'Query {q} already has a Query Store hint. A new hint replaces it, so this section stopped. Nothing was changed.', 16, 1);");
        sb.AppendLine("    RETURN;");
        sb.AppendLine("END");
        sb.AppendLine($"EXEC sys.sp_query_store_set_hints @query_id = {q}, @query_hints = N'{RowGoalHint.Replace("'", "''", StringComparison.Ordinal)}';");
        sb.AppendLine($"SELECT query_hint_id, query_hint_text, last_query_hint_failure_reason_desc, query_hint_failure_count FROM sys.query_store_query_hints WHERE query_id = {q};");
        sb.AppendLine("GO");
        sb.AppendLine();

        sb.AppendLine("/* ============ 3. VERIFY after the app has run the query again. ============");
        sb.AppendLine("   3b (the plan cache, what is compiled right now) shows the hint in force: expect query_store_hint_used set.");
        sb.AppendLine("   3a may show no new plan id. Query Store keeps one row per plan shape, so an existing plan id can show an older");
        sb.AppendLine($"   hint id, or none. Compare the 3c rows with plan {p}. In 3d, last_query_hint_failure_reason_desc must read NONE.");
        sb.AppendLine("   Plan-cache rows match by query_plan_hash. Never match on query_hash: changing the hints changes it. */");
        sb.AppendLine("SET NOCOUNT ON;");
        sb.AppendLine($"DECLARE @query_id bigint = {q};");
        sb.AppendLine();
        sb.AppendLine("-- 3a. From Query Store, by query_id and the hint id in the plan XML.");
        sb.AppendLine("WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')");
        sb.AppendLine("SELECT p.plan_id, p.last_execution_time, p.count_compiles,");
        sb.AppendLine("       px.plan_xml.value('(//StmtSimple/@QueryStoreStatementHintId)[1]', 'int') AS query_store_hint_used");
        sb.AppendLine("FROM sys.query_store_plan p");
        sb.AppendLine("CROSS APPLY (SELECT TRY_CAST(p.query_plan AS xml) AS plan_xml) px");
        sb.AppendLine("WHERE p.query_id = @query_id");
        sb.AppendLine("ORDER BY p.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine("-- 3b. From the plan cache (what is compiled right now), by query_plan_hash.");
        sb.AppendLine("WITH XMLNAMESPACES (DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')");
        sb.AppendLine("SELECT p.plan_id, qs.last_execution_time, qs.execution_count,");
        sb.AppendLine("       qp.query_plan.value('(//StmtSimple/@QueryStoreStatementHintId)[1]', 'int') AS query_store_hint_used");
        sb.AppendLine("FROM sys.query_store_plan p");
        sb.AppendLine(PlanCacheByPlanHash);
        sb.AppendLine(PlanAttributesApply);
        sb.AppendLine("CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) qp");
        sb.AppendLine("WHERE p.query_id = @query_id AND " + ThisDatabaseOnly);
        sb.AppendLine("ORDER BY qs.last_execution_time DESC;");
        sb.AppendLine();
        sb.AppendLine(PerPlanSplitSql);
        sb.AppendLine();
        sb.AppendLine("-- 3d. The hint itself: failure reason NONE means SQL Server applied it.");
        sb.AppendLine("SELECT query_hint_id, query_hint_text, last_query_hint_failure_reason_desc, query_hint_failure_count");
        sb.AppendLine("FROM sys.query_store_query_hints WHERE query_id = @query_id;");
        sb.AppendLine("GO");
        sb.AppendLine();

        // R2-3: the undo clears the hints only while the query still carries the hint this script sets, so it never
        // removes a hint someone else set later. SQL Server stores query_hint_text as given (PROVED on 2025: meta
        // evidence/hint-override-2026-09-29/gate/live/ag2-wholefile16.out reads back RowGoalHint unchanged).
        AppendUndoHeader(sb);
        sb.AppendLine("IF @run_undo = 1");
        sb.AppendLine("BEGIN");
        sb.AppendLine($"    IF EXISTS (SELECT 1 FROM sys.query_store_query_hints WHERE query_id = {q} AND query_hint_text = N'{RowGoalHint.Replace("'", "''", StringComparison.Ordinal)}')");
        sb.AppendLine($"        EXEC sys.sp_query_store_clear_hints @query_id = {q};");
        sb.AppendLine("    ELSE");
        sb.AppendLine($"        PRINT N'Query {q} does not carry the hint this script sets: another hint is in place, or none. This undo changed nothing.';");
        sb.AppendLine("END");
        sb.AppendLine("ELSE");
        sb.AppendLine($"    PRINT N'Undo not run: @run_undo is 0. The hints on query {q} are unchanged.';");
        sb.AppendLine("GO");
    }

    /// <summary>The one Query Store hint this script sets (M5, PROVED probe D1), shared by the fix and the undo's match.</summary>
    internal const string RowGoalHint = "OPTION(USE HINT('DISABLE_OPTIMIZER_ROWGOAL'))";
}
