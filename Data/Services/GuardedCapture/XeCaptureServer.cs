/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.ChangeVerification;
using SQLTriage.Data.Services.QueryContext;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>A top statement of a database from the plan cache (sys.dm_exec_query_stats): its hash and total elapsed ms.</summary>
public sealed record PlanCacheTopQuery(WatchedDatabase Database, string QueryHash, double TotalElapsedMs);

/// <summary>Every round trip the guarded Extended Events capture makes, behind one seam so it is tested without a server.
/// The real one is <see cref="SqlXeCaptureServer"/>. Reads return null (or a state) on failure; DDL throws, and the caller
/// journals the outcome.</summary>
public interface IXeCaptureServer
{
    Task<LoadSample?> ReadLoadAsync(CancellationToken ct);
    Task<DatabaseIdRead> ReadDatabaseIdsAsync(CancellationToken ct);
    /// <summary>True / false = the login does / does not hold ALTER ANY EVENT SESSION; null = the check failed.</summary>
    Task<bool?> CanManageSessionsAsync(CancellationToken ct);
    Task<(IReadOnlyList<PlanCacheTopQuery> Rows, string? State)> ReadTopQueriesAsync(IReadOnlyList<WatchedDatabase> databases, CancellationToken ct);
    /// <summary>Session names starting with the prefix, and the server's clock; null on failure.</summary>
    Task<(IReadOnlyList<string> Names, DateTime ServerUtc)?> ListOwnSessionsAsync(CancellationToken ct);
    Task ExecuteDdlAsync(string sql, CancellationToken ct);
    /// <summary>The ring buffer of a STARTED session; null when the session or its target is not there (stopped or gone).</summary>
    Task<XeRingRead?> ReadRingAsync(string sessionName, CancellationToken ct);
    /// <summary>M4-a: the histogram of a STARTED histogram session; null when it is not there or the read failed.</summary>
    Task<XeHistogramRead?> ReadHistogramAsync(string sessionName, CancellationToken ct);
}

/// <summary>
/// The real server side of the guarded capture: every connection string per server through
/// <see cref="ServerConnection.GetConnectionString(string, string)"/> (ServerListConnectionCensusTests), every command in ONE
/// method with the session-safety preamble (SessionSafetyCensusTests): READ UNCOMMITTED and a lock timeout on the reads; on
/// the DDL, ANSI_WARNINGS and the lock timeout only (a write gets no READ UNCOMMITTED).
/// </summary>
public sealed class SqlXeCaptureServer : IXeCaptureServer
{
    public const int ReadTimeoutSeconds = 15;
    public const int LoadTimeoutSeconds = 5;
    public const int DdlTimeoutSeconds = 15;
    public const int RingTimeoutSeconds = 30;
    /// <summary>The statements a Before capture follows (H10): the top 10 by elapsed time across the plan's databases.</summary>
    public const int FollowTop = 10;

    private readonly ServerConnection _conn;
    private readonly string _server;

    public SqlXeCaptureServer(ServerConnection conn, string server)
    {
        _conn = conn;
        _server = server;
    }

    private string Cs => _conn.GetConnectionString(_server, "master");

    /// <summary>THE one command site. <paramref name="write"/> = DDL: no READ UNCOMMITTED. Stage B1b (d): ONE deadline token
    /// (<see cref="GuardedCaptureBudget.CallDeadlineSeconds"/>) covers the connection open AND the command, so no round trip
    /// outlives its stated bound whatever the saved connection's ConnectTimeout is; the body gets that token.</summary>
    private async Task<T> RunAsync<T>(string sql, bool write, int timeoutSeconds, Func<SqlCommand, CancellationToken, Task<T>> body, CancellationToken ct,
        string? nameParameter = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(GuardedCaptureBudget.CallDeadlineSeconds(timeoutSeconds)));
        var token = deadline.Token;
        await using var conn = new SqlConnection(Cs);
        await conn.OpenAsync(token);
        var prefix = write ? SqlSessionSafety.BuildPrefix(readUncommitted: false) : SqlSessionSafety.DefaultPrefix;
        await using var cmd = new SqlCommand(prefix + sql, conn) { CommandTimeout = timeoutSeconds };
        if (nameParameter is not null) cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = nameParameter;
        return await body(cmd, token);
    }

    public async Task<LoadSample?> ReadLoadAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(XeSessionSql.LoadSql, false, LoadTimeoutSeconds, async (cmd, t) =>
            {
                await using var r = await cmd.ExecuteReaderAsync(t);
                if (!await r.ReadAsync(t) || r.IsDBNull(0) || r.IsDBNull(4)) return null;
                return new LoadSample(Convert.ToInt64(r.GetValue(0)), Convert.ToInt32(r.GetValue(1)), r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2)),
                    Convert.ToInt32(r.GetValue(3)), Convert.ToInt64(r.GetValue(4)), DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc));
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception) { return null; }
    }

    public Task<DatabaseIdRead> ReadDatabaseIdsAsync(CancellationToken ct) => ChangeVerificationDatabaseReader.ReadAsync(Cs, ct);

    public async Task<bool?> CanManageSessionsAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(XeSessionSql.PermissionSql, false, ReadTimeoutSeconds, async (cmd, t) =>
            {
                var v = await cmd.ExecuteScalarAsync(t);
                return v is null || v is DBNull ? (bool?)null : Convert.ToInt32(v) == 1;
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception) { return null; }
    }

    public async Task<(IReadOnlyList<PlanCacheTopQuery> Rows, string? State)> ReadTopQueriesAsync(IReadOnlyList<WatchedDatabase> databases, CancellationToken ct)
    {
        var rows = new List<PlanCacheTopQuery>();
        try
        {
            await using var c = new SqlConnection(Cs);
            await c.OpenAsync(ct);
            foreach (var db in databases)
                foreach (var q in await QueryContextService.ReadTopHashesAsync(c, db.Id, ct))
                    rows.Add(new PlanCacheTopQuery(db, q.QueryHash, q.TotalElapsedMs));
            return (rows, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException("Operation cancelled", cancelEx, ct); throw; }
        catch (Exception ex) { return (rows, ChangeVerificationFailure.Classify(ex)); }
    }

    public async Task<(IReadOnlyList<string> Names, DateTime ServerUtc)?> ListOwnSessionsAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(XeSessionSql.ListSql, false, ReadTimeoutSeconds, async (cmd, t) =>
            {
                var names = new List<string>();
                DateTime now = default;
                await using var r = await cmd.ExecuteReaderAsync(t);
                while (await r.ReadAsync(t))
                {
                    if (!r.IsDBNull(0)) names.Add(r.GetString(0));
                    now = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc);
                }
                return ((IReadOnlyList<string>)names, now);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception) { return null; }
    }

    public Task ExecuteDdlAsync(string sql, CancellationToken ct) =>
        RunAsync(sql, true, DdlTimeoutSeconds, async (cmd, t) => { await cmd.ExecuteNonQueryAsync(t); return 0; }, ct);

    public async Task<XeRingRead?> ReadRingAsync(string sessionName, CancellationToken ct) =>
        await RunAsync(XeSessionSql.ReadSql, false, RingTimeoutSeconds, async (cmd, t) =>
        {
            await using var r = await cmd.ExecuteReaderAsync(t);
            if (!await r.ReadAsync(t)) return null;
            var de = r.IsDBNull(0) ? 0 : Convert.ToInt64(r.GetValue(0));
            var dbuf = r.IsDBNull(1) ? 0 : Convert.ToInt64(r.GetValue(1));
            var xml = r.IsDBNull(2) ? null : r.GetString(2);
            var ticks = r.IsDBNull(3) ? 0 : Convert.ToInt64(r.GetValue(3));
            var (events, truncated, dropped) = XeSessionSql.ParseRing(xml);
            return new XeRingRead(events, truncated, dropped, de, dbuf, ticks) { Wrapped = XeRingCoverage.Parse(xml)?.Wrapped == true };
        }, ct, nameParameter: sessionName);

    public async Task<XeHistogramRead?> ReadHistogramAsync(string sessionName, CancellationToken ct)
    {
        try
        {
            return await RunAsync(XeSessionSql.ReadHistogramSql, false, RingTimeoutSeconds, async (cmd, t) =>
            {
                await using var r = await cmd.ExecuteReaderAsync(t);
                if (!await r.ReadAsync(t) || r.IsDBNull(0)) return null;
                return XeSessionSql.ParseHistogram(r.GetString(0));
            }, ct, nameParameter: sessionName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception cancelEx) when (ct.IsCancellationRequested) { throw new OperationCanceledException("Operation cancelled", cancelEx, ct); }
        catch (Exception) { return null; }
    }
}
