/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.ChangeVerification;

namespace SQLTriage.Data.Services.GuardedCapture;

/// <summary>The columns of one database, or the named state that replaced them.</summary>
public sealed record ProfileList(IReadOnlyList<ProfileColumn> Columns, string? State);

/// <summary>What one profiling statement returned: rows read (null = no usable data, e.g. an empty histogram), NULL rows and
/// the longest length, all computed on the server; or the named state that replaced them.</summary>
public sealed record ProfileResult(double? Rows, double? NullRows, double? MaxLength, string? State)
{
    public static ProfileResult Failed(string state) => new(null, null, null, state);
}

/// <summary>Every round trip data profiling makes, behind one seam so it is tested without a server. The real one is
/// <see cref="SqlProfilingServer"/>: ONE session for the whole pass (so its own cpu_time is the pass's CPU), every statement
/// with the session-safety prefix. Reads return a state on a server-side failure; the caller's token cancels them.</summary>
public interface IProfilingServer : IAsyncDisposable
{
    Task<LoadSample?> ReadLoadAsync(CancellationToken ct);
    /// <summary>This session's cpu_time in ms; null when it could not be read.</summary>
    Task<long?> OwnCpuMsAsync(CancellationToken ct);
    Task<ProfileList> ListColumnsAsync(string database, CancellationToken ct);
    Task<ProfileResult> MeasureAsync(ProfileColumn column, string method, CancellationToken ct);
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
}

/// <summary>
/// The real server side of data profiling. One <see cref="SqlConnection"/> opened through
/// <see cref="ServerConnection.GetConnectionString(string, string)"/> and moved between the plan's databases with
/// ChangeDatabase, so <see cref="OwnCpuMsAsync"/> measures every statement of the pass. THE one command site is
/// <see cref="RunAsync{T}"/>: <see cref="SqlSessionSafety.DefaultPrefix"/> (READ UNCOMMITTED, LOCK_TIMEOUT) on every read
/// (SessionSafetyCensusTests), CommandTimeout <see cref="GuardedCaptureBudget.ProfilingStatementSeconds"/>, and the
/// caller's token (the reader's per-call deadline) on the open and the command. Read-only: nothing here writes.
/// </summary>
public sealed class SqlProfilingServer : IProfilingServer
{
    /// <summary>Permission errors: SELECT denied (229), VIEW DATABASE STATE (262, 297, 300), database access (916, 4060).</summary>
    private static readonly HashSet<int> NoPermission = new() { 229, 262, 297, 300, 916, 4060, 8189 };

    private readonly ServerConnection _conn;
    private readonly string _server;
    private SqlConnection? _sql;

    public SqlProfilingServer(ServerConnection conn, string server)
    {
        _conn = conn;
        _server = server;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        if (_sql is { State: System.Data.ConnectionState.Open } open) return open;
        if (_sql is not null) await _sql.DisposeAsync();
        _sql = new SqlConnection(_conn.GetConnectionString(_server, "master"));
        await _sql.OpenAsync(ct);
        return _sql;
    }

    /// <summary>THE one database switch of the profiling session (OptionalDatabaseOpenCensusTests names it as an exemption):
    /// it asks OptionalDatabaseGuard.Shared first, so ChangeDatabase only ever targets a database master says this login can
    /// open. Returns null when switched (or already there), else the named state and no switch.</summary>
    private async Task<string?> SwitchToAsync(SqlConnection conn, string database, CancellationToken ct)
    {
        if (string.Equals(conn.Database, database, StringComparison.OrdinalIgnoreCase)) return null;
        var state = await SQLTriage.Data.OptionalDatabaseGuard.Shared.CheckAsync(_conn.GetConnectionString(_server, "master"), database, ct);
        if (state != SQLTriage.Data.OptionalDatabaseState.Available)
            return state == SQLTriage.Data.OptionalDatabaseState.Absent
                ? ChangeVerificationText.DatabaseNotFound : ChangeVerificationText.NoPermission("CONNECT on this database");
        await conn.ChangeDatabaseAsync(database, ct);
        return null;
    }

    /// <summary>THE one command site: the prefix, the statement timeout, the caller's token.</summary>
    private async Task<T> RunAsync<T>(string sql, Func<SqlCommand, CancellationToken, Task<T>> body, CancellationToken ct)
    {
        var conn = await OpenAsync(ct);
        await using var cmd = new SqlCommand(SqlSessionSafety.DefaultPrefix + sql, conn) { CommandTimeout = GuardedCaptureBudget.ProfilingStatementSeconds };
        return await body(cmd, ct);
    }

    public async Task<LoadSample?> ReadLoadAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(XeSessionSql.LoadSql, async (cmd, t) =>
            {
                await using var r = await cmd.ExecuteReaderAsync(t);
                if (!await r.ReadAsync(t) || r.IsDBNull(0) || r.IsDBNull(4)) return null;
                return new LoadSample(Convert.ToInt64(r.GetValue(0)), Convert.ToInt32(r.GetValue(1)), r.IsDBNull(2) ? 0 : Convert.ToInt64(r.GetValue(2)),
                    Convert.ToInt32(r.GetValue(3)), Convert.ToInt64(r.GetValue(4)), DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc));
            }, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception) { return null; }
    }

    public async Task<long?> OwnCpuMsAsync(CancellationToken ct)
    {
        try
        {
            return await RunAsync(ProfilingSql.OwnCpu, async (cmd, t) =>
            {
                var v = await cmd.ExecuteScalarAsync(t);
                return v is null || v is DBNull ? (long?)null : Convert.ToInt64(v);
            }, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception) { return null; }
    }

    public async Task<ProfileList> ListColumnsAsync(string database, CancellationToken ct)
    {
        try
        {
            var conn = await OpenAsync(ct);
            if (await SwitchToAsync(conn, database, ct) is { } refused) return new ProfileList(Array.Empty<ProfileColumn>(), refused);
            return await RunAsync(ProfilingSql.List, async (cmd, t) =>
            {
                var rows = new List<ProfileColumn>();
                await using var r = await cmd.ExecuteReaderAsync(t);
                while (await r.ReadAsync(t))
                    rows.Add(new ProfileColumn(database, r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), Convert.ToInt32(r.GetValue(4)) == 1,
                        r.IsDBNull(5) ? 0 : Convert.ToInt64(r.GetValue(5)), r.IsDBNull(6) ? null : Convert.ToInt32(r.GetValue(6))));
                return new ProfileList(rows, null);
            }, ct);
        }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException(ct); throw; }
        catch (SqlException s) when (s.Number == 911) { return new ProfileList(Array.Empty<ProfileColumn>(), ChangeVerificationText.DatabaseNotFound); }
        catch (SqlException s) when (s.Number is 916 or 4060) { return new ProfileList(Array.Empty<ProfileColumn>(), ChangeVerificationText.NoPermission("CONNECT on this database")); }
        catch (SqlException s) when (NoPermission.Contains(s.Number)) { return new ProfileList(Array.Empty<ProfileColumn>(), ChangeVerificationText.NoPermission("VIEW DATABASE STATE")); }
        catch (Exception ex) { return new ProfileList(Array.Empty<ProfileColumn>(), ChangeVerificationFailure.Classify(ex)); }
    }

    public async Task<ProfileResult> MeasureAsync(ProfileColumn column, string method, CancellationToken ct)
    {
        try
        {
            var conn = await OpenAsync(ct);
            if (await SwitchToAsync(conn, column.Database, ct) is { } refused) return new ProfileResult(null, null, null, refused);
            return await RunAsync(ProfilingSql.For(column, method), async (cmd, t) =>
            {
                await using var r = await cmd.ExecuteReaderAsync(t);
                if (!await r.ReadAsync(t)) return new ProfileResult(null, null, null, null);
                double? D(int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i));
                return new ProfileResult(D(0), D(1), D(2), null);
            }, ct);
        }
        // K5 (CancelledReadLoggedAsFailureCensusTests): a cancelled read is not a failure. Decided by CancellationClassifier.IsCancelled.
        catch (Exception cancelEx) when (CancellationClassifier.IsCancelled(cancelEx, ct)) { CancellationClassifier.LogCoincident(null, cancelEx); if (ct.IsCancellationRequested) throw new OperationCanceledException(ct); throw; }
        catch (SqlException s) when (s.Number == 911) { return ProfileResult.Failed(ChangeVerificationText.DatabaseNotFound); }
        catch (SqlException s) when (NoPermission.Contains(s.Number)) { return ProfileResult.Failed(GuardedCaptureText.NoTablePermission); }
        catch (SqlException s) when (s.Number == 208 || s.Number == 207) { return ProfileResult.Failed(GuardedCaptureText.ColumnNotFound); }
        catch (Exception ex) { return ProfileResult.Failed(ChangeVerificationFailure.Classify(ex)); }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

    public async ValueTask DisposeAsync()
    {
        if (_sql is not null) await _sql.DisposeAsync();
        _sql = null;
    }
}
