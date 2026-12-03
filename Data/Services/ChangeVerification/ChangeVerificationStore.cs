/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// THE DURABLE STORE of the verification loop (brief R1, I5, I6): <c>Data/change-verification.db</c>, encrypted, opened the
/// ServerConfigBaselineService way (SqliteCipherHelper.OpenEncrypted, CREATE TABLE IF NOT EXISTS, WAL). Desktop and service
/// share the install folder and so this file; the one-capture-per-server rule is therefore a SQLite claim
/// (<see cref="TryClaim"/>), never an in-memory lock. Its fallback policy is Refuse (SqliteCipherHelper.FallbackByStore):
/// it holds DBA-entered applied times and baselines no scan can re-derive.
/// INVARIANT: this is the ONLY type in namespace SQLTriage.Data.Services.ChangeVerification that runs a SqliteCommand
/// (census Gated/ChangeVerificationReadOnlyCensusTests).
/// </summary>
public sealed class ChangeVerificationStore
{
    public const string FileName = "change-verification.db";

    /// <summary>A Running row older than this is a failed capture (I6), never re-run in a loop.</summary>
    public static readonly TimeSpan StaleRunning = TimeSpan.FromMinutes(10);

    /// <summary>A failed capture runs at most this many times in all (R7: it retries once at the next tick).</summary>
    public const int MaxAttempts = 2;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly ILogger<ChangeVerificationStore> _logger;
    private readonly string _connectionString;

    public ChangeVerificationStore(ILogger<ChangeVerificationStore> logger, string? dbPath = null)
    {
        _logger = logger;
        var path = dbPath ?? Path.Combine(AppContext.BaseDirectory, "Data", FileName);
        // ConnectionString pooling guard: ChangeVerificationStoreResilienceTests
        _connectionString = $"Data Source={path};Mode=ReadWriteCreate;Default Timeout=15";
        // Gate D1: a store that cannot open must not throw from its constructor, or the ScheduledTaskEngine that resolves
        // IChangeVerificationTick (and the Change plan button) fail with it. Later calls fail on their own and are caught there.
        // Guard: Gated/ChangeVerificationStoreResilienceTests.
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            InitializeSchema();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Change verification store could not be opened; change checks will not run until it can.");
        }
    }

    private SqliteConnection Open() => SqliteCipherHelper.OpenEncrypted(_connectionString);

    private void InitializeSchema()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS change_plans (
                plan_id            TEXT PRIMARY KEY,
                server             TEXT NOT NULL,
                run_file           TEXT NOT NULL,
                generated_utc      TEXT NOT NULL,
                plan_json          TEXT NOT NULL,
                status             TEXT NOT NULL,
                applied_utc        TEXT NULL,
                applied_server_utc TEXT NULL,
                applied_marked_utc TEXT NULL,
                applied_by         TEXT NULL
            );
            -- No secondary index: a few hundred rows per install (IndexDdlEmissionCensusTests keeps index DDL in IndexDdl).
            CREATE TABLE IF NOT EXISTS plan_captures (
                id                   INTEGER PRIMARY KEY AUTOINCREMENT,
                plan_id              TEXT NOT NULL,
                kind                 TEXT NOT NULL,
                due_utc              TEXT NOT NULL,
                started_utc          TEXT NULL,
                ran_utc              TEXT NULL,
                app_utc_start        TEXT NULL,
                server_utc_start     TEXT NULL,
                server_utc_end       TEXT NULL,
                sqlserver_start_time TEXT NULL,
                state                TEXT NOT NULL,
                attempts             INTEGER NOT NULL DEFAULT 0,
                failure              TEXT NULL,
                metrics_json         TEXT NULL
            );
";
        cmd.ExecuteNonQuery();
    }

    private static string T(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
    private static object TN(DateTime? t) => t is { } v ? T(v) : DBNull.Value;
    private static DateTime? D(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTime.Parse(r.GetString(i), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>R1/R2: a new plan, status Made, with its Before capture due at <paramref name="beforeDueUtc"/>.</summary>
    public void SavePlan(StoredPlan plan, DateTime beforeDueUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction(deferred: false);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO change_plans (plan_id, server, run_file, generated_utc, plan_json, status)
                                VALUES (@id, @server, @run, @gen, @json, @status);";
            cmd.Parameters.AddWithValue("@id", plan.PlanId);
            cmd.Parameters.AddWithValue("@server", plan.Server);
            cmd.Parameters.AddWithValue("@run", plan.RunFile);
            cmd.Parameters.AddWithValue("@gen", T(plan.GeneratedUtc));
            cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(plan, Json));
            cmd.Parameters.AddWithValue("@status", PlanStatus.Made.ToString());
            cmd.ExecuteNonQuery();
        }
        InsertCapture(conn, tx, plan.PlanId, CaptureKind.Before, beforeDueUtc);
        tx.Commit();
    }

    private static void InsertCapture(SqliteConnection conn, SqliteTransaction tx, string planId, CaptureKind kind, DateTime dueUtc)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO plan_captures (plan_id, kind, due_utc, state) VALUES (@p, @k, @d, @s);";
        cmd.Parameters.AddWithValue("@p", planId);
        cmd.Parameters.AddWithValue("@k", kind.ToString());
        cmd.Parameters.AddWithValue("@d", T(dueUtc));
        cmd.Parameters.AddWithValue("@s", CaptureState.Due.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>R2: another Before capture, due now (only while the plan is not applied; the caller checks).</summary>
    public void AddBefore(string planId, DateTime dueUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction(deferred: false);
        InsertCapture(conn, tx, planId, CaptureKind.Before, dueUtc);
        tx.Commit();
    }

    /// <summary>R3: the plan is Applied at the stated time (app clock and its server-time conversion), and its three
    /// checks are due at applied + 1 h, 24 h and 7 d (app clock). One transaction, refused if already applied.</summary>
    public bool MarkApplied(string planId, DateTime appliedUtc, DateTime appliedServerUtc, DateTime markedUtc, string? by)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction(deferred: false);
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"UPDATE change_plans SET status = @applied, applied_utc = @a, applied_server_utc = @as,
                                applied_marked_utc = @m, applied_by = @by WHERE plan_id = @id AND status = @made;";
            cmd.Parameters.AddWithValue("@applied", PlanStatus.Applied.ToString());
            cmd.Parameters.AddWithValue("@made", PlanStatus.Made.ToString());
            cmd.Parameters.AddWithValue("@a", T(appliedUtc));
            cmd.Parameters.AddWithValue("@as", T(appliedServerUtc));
            cmd.Parameters.AddWithValue("@m", T(markedUtc));
            cmd.Parameters.AddWithValue("@by", (object?)by ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@id", planId);
            if (cmd.ExecuteNonQuery() != 1) return false;
        }
        InsertCapture(conn, tx, planId, CaptureKind.H1, appliedUtc.AddHours(1));
        InsertCapture(conn, tx, planId, CaptureKind.H24, appliedUtc.AddHours(24));
        InsertCapture(conn, tx, planId, CaptureKind.W1, appliedUtc.AddDays(7));
        tx.Commit();
        return true;
    }

    public PlanRow? GetPlan(string planId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = PlanSelect + " WHERE plan_id = @id;";
        cmd.Parameters.AddWithValue("@id", planId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPlan(r) : null;
    }

    /// <summary>
    /// Stored plans, newest first. <paramref name="server"/> given: that server's newest 500 (the Change plan card's
    /// list). <paramref name="server"/> null (the runner's read): the newest 500 of all servers AND every plan that
    /// still has a capture Due or Running, however old the plan is. K14 (W2R2): the runner joins due captures to this
    /// list, so a plan outside the newest 500 used to have its due captures dropped without a word.
    /// Guard: Gated/A2Tail2GatedSiteTests.
    /// </summary>
    public IReadOnlyList<PlanRow> GetPlans(string? server = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (server is null)
        {
            cmd.CommandText = PlanSelect + NewestOrOpenPlansTail;
            cmd.Parameters.AddWithValue("@due", CaptureState.Due.ToString());
            cmd.Parameters.AddWithValue("@running", CaptureState.Running.ToString());
        }
        else
        {
            cmd.CommandText = PlanSelect + " WHERE server = @s ORDER BY generated_utc DESC LIMIT 500;";
            cmd.Parameters.AddWithValue("@s", server);
        }
        using var r = cmd.ExecuteReader();
        var list = new List<PlanRow>();
        while (r.Read()) list.Add(ReadPlan(r));
        return list;
    }

    /// <summary>The all-servers tail of <see cref="GetPlans"/>: the newest 500 plans, plus every plan with an open capture.</summary>
    private const string NewestOrOpenPlansTail =
        " WHERE plan_id IN (SELECT plan_id FROM change_plans ORDER BY generated_utc DESC LIMIT 500)"
        + " OR plan_id IN (SELECT plan_id FROM plan_captures WHERE state IN (@due, @running))"
        + " ORDER BY generated_utc DESC;";

    private const string PlanSelect = "SELECT plan_json, status, applied_utc, applied_server_utc, applied_marked_utc, applied_by FROM change_plans";

    private static PlanRow ReadPlan(SqliteDataReader r) => new(
        JsonSerializer.Deserialize<StoredPlan>(r.GetString(0), Json)!,
        Enum.Parse<PlanStatus>(r.GetString(1)), D(r, 2), D(r, 3), D(r, 4), r.IsDBNull(5) ? null : r.GetString(5));

    public IReadOnlyList<CaptureRow> GetCaptures(string planId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = CaptureSelect + " WHERE plan_id = @p ORDER BY id;";
        cmd.Parameters.AddWithValue("@p", planId);
        return ReadCaptures(cmd);
    }

    public CaptureRow? GetCapture(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = CaptureSelect + " WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        var rows = ReadCaptures(cmd);
        return rows.Count == 1 ? rows[0] : null;
    }

    /// <summary>
    /// I5: every capture in state Due whose due time has passed on the app clock, oldest first. A check that came due
    /// while the app was down is still Due, so it is returned here at the next tick and runs then (the report shows its
    /// due and ran times). Guard: Gated/ChangeVerificationLoopTests (mutation m3).
    /// </summary>
    public IReadOnlyList<CaptureRow> GetDue(DateTime nowUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = CaptureSelect + " WHERE state = @due AND due_utc <= @now ORDER BY due_utc, id LIMIT 200;";
        cmd.Parameters.AddWithValue("@due", CaptureState.Due.ToString());
        cmd.Parameters.AddWithValue("@now", T(nowUtc));
        return ReadCaptures(cmd);
    }

    private const string CaptureSelect = @"SELECT id, plan_id, kind, due_utc, started_utc, ran_utc, app_utc_start, server_utc_start,
        server_utc_end, sqlserver_start_time, state, attempts, failure, metrics_json FROM plan_captures";

    private static List<CaptureRow> ReadCaptures(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<CaptureRow>();
        while (r.Read())
            list.Add(new CaptureRow(r.GetInt64(0), r.GetString(1), Enum.Parse<CaptureKind>(r.GetString(2)), D(r, 3)!.Value, D(r, 4), D(r, 5),
                D(r, 6), D(r, 7), D(r, 8), D(r, 9), Enum.Parse<CaptureState>(r.GetString(10)), r.GetInt32(11),
                r.IsDBNull(12) ? null : r.GetString(12),
                r.IsDBNull(13) ? null : JsonSerializer.Deserialize<CaptureMetrics>(r.GetString(13), Json)));
        return list;
    }

    /// <summary>
    /// I6, THE DURABLE CLAIM: Due -> Running with started_utc, in ONE SQLite transaction, and only while no other capture
    /// of the same server is Running. True = this caller owns the capture. Two hosts (desktop and service) racing for the
    /// same row: exactly one UPDATE changes it.
    /// </summary>
    public bool TryClaim(long captureId, DateTime nowUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction(deferred: false);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE plan_captures SET state = @running, started_utc = @now, attempts = attempts + 1
            WHERE id = @id AND state = @due
              AND NOT EXISTS (SELECT 1 FROM plan_captures c JOIN change_plans p ON p.plan_id = c.plan_id
                              WHERE c.state = @running
                                AND p.server = (SELECT p2.server FROM change_plans p2 JOIN plan_captures c2 ON c2.plan_id = p2.plan_id WHERE c2.id = @id));";
        cmd.Parameters.AddWithValue("@running", CaptureState.Running.ToString());
        cmd.Parameters.AddWithValue("@due", CaptureState.Due.ToString());
        cmd.Parameters.AddWithValue("@now", T(nowUtc));
        cmd.Parameters.AddWithValue("@id", captureId);
        var won = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return won;
    }

    /// <summary>A finished capture: its times, the server's start time and what it measured.</summary>
    public void Complete(long captureId, DateTime ranUtc, DateTime appUtcStart, DateTime serverUtcStart, DateTime serverUtcEnd,
        DateTime? sqlServerStartTime, CaptureMetrics metrics)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"UPDATE plan_captures SET state = @done, ran_utc = @ran, app_utc_start = @app, server_utc_start = @ss,
            server_utc_end = @se, sqlserver_start_time = @st, failure = NULL, metrics_json = @m WHERE id = @id AND state = @running;";
        cmd.Parameters.AddWithValue("@done", CaptureState.Done.ToString());
        cmd.Parameters.AddWithValue("@running", CaptureState.Running.ToString());
        cmd.Parameters.AddWithValue("@ran", T(ranUtc));
        cmd.Parameters.AddWithValue("@app", T(appUtcStart));
        cmd.Parameters.AddWithValue("@ss", T(serverUtcStart));
        cmd.Parameters.AddWithValue("@se", T(serverUtcEnd));
        cmd.Parameters.AddWithValue("@st", TN(sqlServerStartTime));
        cmd.Parameters.AddWithValue("@m", JsonSerializer.Serialize(metrics, Json));
        cmd.Parameters.AddWithValue("@id", captureId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>R7: a failed capture keeps its named state. Below <see cref="MaxAttempts"/> it goes back to Due (it retries
    /// once, at the next tick); at the cap it is Failed for good. Returns the state it was left in.</summary>
    public CaptureState Fail(long captureId, DateTime ranUtc, string namedState)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction(deferred: false);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE plan_captures SET state = CASE WHEN attempts < @max THEN @due ELSE @failed END,
            ran_utc = @ran, failure = @why WHERE id = @id AND state = @running;
            SELECT state FROM plan_captures WHERE id = @id;";
        cmd.Parameters.AddWithValue("@max", MaxAttempts);
        cmd.Parameters.AddWithValue("@due", CaptureState.Due.ToString());
        cmd.Parameters.AddWithValue("@failed", CaptureState.Failed.ToString());
        cmd.Parameters.AddWithValue("@running", CaptureState.Running.ToString());
        cmd.Parameters.AddWithValue("@ran", T(ranUtc));
        cmd.Parameters.AddWithValue("@why", namedState);
        cmd.Parameters.AddWithValue("@id", captureId);
        var state = Enum.Parse<CaptureState>((string)cmd.ExecuteScalar()!);
        tx.Commit();
        return state;
    }

    /// <summary>I6: every Running row whose claim is older than <see cref="StaleRunning"/> is a failed capture with the
    /// named state "did not finish" (it may still retry once under <see cref="MaxAttempts"/>, never in a loop).</summary>
    public IReadOnlyList<(CaptureRow Row, CaptureState LeftIn)> FailStale(DateTime nowUtc)
    {
        var stale = new List<CaptureRow>();
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = CaptureSelect + " WHERE state = @running AND started_utc < @cut;";
            cmd.Parameters.AddWithValue("@running", CaptureState.Running.ToString());
            cmd.Parameters.AddWithValue("@cut", T(nowUtc - StaleRunning));
            stale.AddRange(ReadCaptures(cmd));
        }
        var result = new List<(CaptureRow, CaptureState)>();
        foreach (var row in stale) result.Add((row, Fail(row.Id, nowUtc, ChangeVerificationText.CaptureDidNotFinish)));
        if (result.Count > 0) _logger.LogWarning("Change verification: {Count} capture(s) did not finish within {Minutes} minutes", result.Count, StaleRunning.TotalMinutes);
        return result;
    }
}
