/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (lane bundle-alert-round-trips, member R, I-R): <b>no pooled rent issues a SQL command outside its
/// caller's budget, and no session state a borrower leaves behind reaches the next borrower</b> (the ten SET states and
/// the rollback of the old <c>SessionResetSql</c>, plus the database context). Since the lane the pool CLOSES a returned
/// connection and SqlClient's own pool resets it on the next open; these tests prove that reset live, on the SAME physical
/// connection (same spid), through the product's <see cref="SqlConnectionPoolService"/> and Microsoft.Data.SqlClient.
///
/// <para>What they pin: every state is the fresh-login value on the next rent (ROWCOUNT read back directly, as a row
/// count), EXCEPT the isolation level, which SqlClient's reset leaves alone (brief F3) and which the session-safety prefix
/// therefore sets in both of its forms (critic C3a); an open T-SQL transaction is rolled back before the next borrower's
/// first statement (it SURVIVES the close itself, critic C2, so that is logged, not asserted); a session killed while idle
/// gives a working connection or a clean failure on the next rent, never a hang; a rent of a reused connection plus one
/// query is ONE round trip (the reset rides the query).</para>
///
/// <para>INVOCATION: set <c>SQLTRIAGE_LIVE_INSTANCE</c> to one instance, or several separated by <c>;</c>, from
/// <c>lpc:MSI\NEW2022</c> and <c>lpc:MSI\OLD2017</c> only (the tests open a transaction, take an application lock and KILL
/// their OWN idle session; that is allowed on those two). Run inside a build-mutex slot-1 window. Each test makes its own
/// native pool (a unique application name, Max Pool Size 1), so it reuses only connections it opened itself.</para>
/// </summary>
public sealed class SqlConnectionPoolNativeResetLiveTests
{
    private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
    private readonly ITestOutputHelper _out;
    public SqlConnectionPoolNativeResetLiveTests(ITestOutputHelper output) => _out = output;

    private static IEnumerable<string> Instances()
    {
        var list = LiveFactAttribute.RequireArmed(InstanceVar).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var i in list)
            Assert.True(i.Contains("NEW2022", StringComparison.OrdinalIgnoreCase) || i.Contains("OLD2017", StringComparison.OrdinalIgnoreCase),
                "these tests open a transaction and KILL their own session: NEW2022 and OLD2017 only; got " + i);
        return list;
    }

    /// <summary>A connection string the way <c>ServerConnection.GetConnectionString</c> builds one (pooling on), with a
    /// unique application name so this test owns its native pool, and Max Pool Size 1 so a re-open IS a reuse.</summary>
    private static string PoolString(string instance) => new SqlConnectionStringBuilder
    {
        DataSource = instance, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true,
        ApplicationName = "SQLTriage-rt-" + Guid.NewGuid().ToString("N").Substring(0, 12), Pooling = true, MaxPoolSize = 1, MinPoolSize = 0,
        ConnectTimeout = 15,
    }.ConnectionString;

    private static string Side(string instance) => new SqlConnectionStringBuilder
    {
        DataSource = instance, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true,
        ApplicationName = "sqltriage-rt-side", Pooling = false,
    }.ConnectionString;

    private static SqlConnectionPoolService NewPool() => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionPool:MaxPerServer"] = "1", ["ConnectionPool:TimeoutSeconds"] = "10",
        }).Build(),
        NullLogger<SqlConnectionPoolService>.Instance);

    private static async Task<object?> Scalar(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 };
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task<object?> SideScalar(string instance, string sql)
    {
        await using var c = new SqlConnection(Side(instance));
        await c.OpenAsync();
        return await Scalar(c, sql);
    }

    private const string ReadBack =
        "SELECT CONCAT('iso=', s.transaction_isolation_level, ';lock_timeout=', s.lock_timeout, ';text_size=', s.text_size, "
        + "';deadlock=', s.deadlock_priority, ';ansi_warnings=', CAST(s.ansi_warnings AS int), ';ansi_nulls=', CAST(s.ansi_nulls AS int), "
        + "';quoted_identifier=', CAST(s.quoted_identifier AS int), ';xact_abort=', CASE WHEN @@OPTIONS & 16384 = 0 THEN 0 ELSE 1 END, "
        + "';nocount=', CASE WHEN @@OPTIONS & 512 = 0 THEN 0 ELSE 1 END, ';db=', DB_NAME(), ';trancount=', @@TRANCOUNT, "
        + "';context_info=', ISNULL(CONVERT(varchar(10), CONTEXT_INFO(), 1), 'null'), ';temp=', ISNULL(CAST(OBJECT_ID('tempdb..#sqlt_leak') AS varchar(20)), 'null')) "
        + "FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID";

    private static async Task<int> RowsOf(SqlConnection c, string sql)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync();
        var n = 0;
        while (await r.ReadAsync()) n++;
        return n;
    }

    [LiveFact(InstanceVar)]
    public async Task Every_state_a_borrower_leaves_is_reset_on_the_next_rent_of_the_same_connection_and_the_prefix_sets_isolation()
    {
        foreach (var instance in Instances())
        {
            using var pool = NewPool();
            var cs = PoolString(instance);

            // The fresh-login values, from a connection of its own (another native pool): what "default" means here.
            string fresh;
            await using (var f = new SqlConnection(Side(instance))) { await f.OpenAsync(); fresh = (string)(await Scalar(f, ReadBack))!; }

            var c1 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var spid1 = Convert.ToInt32(await Scalar(c1, "SELECT @@SPID"));
            await Scalar(c1, "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; SET LOCK_TIMEOUT 1234; SET ROWCOUNT 7; SET TEXTSIZE 100; "
                             + "SET DEADLOCK_PRIORITY HIGH; SET XACT_ABORT ON; SET NOCOUNT ON; SET ANSI_WARNINGS OFF; SET ANSI_NULLS OFF; "
                             + "SET QUOTED_IDENTIFIER OFF; SET CONTEXT_INFO 0x01; USE tempdb; CREATE TABLE #sqlt_leak (i int);");
            var dirty = (string)(await Scalar(c1, ReadBack))!;
            var rowsDirty = await RowsOf(c1, "SELECT TOP (20) object_id FROM sys.all_objects");
            _out.WriteLine($"{instance} fresh: {fresh}");
            _out.WriteLine($"{instance} borrower left (spid {spid1}): {dirty}; TOP 20 rows under its ROWCOUNT = {rowsDirty}");
            // CONTROL: the borrower really did change every state, or the reset below proves nothing.
            Assert.Contains("iso=4;lock_timeout=1234;text_size=100;deadlock=", dirty);
            Assert.Contains(";ansi_warnings=0;ansi_nulls=0;quoted_identifier=0;xact_abort=1;nocount=1;db=tempdb;", dirty);
            Assert.Equal(7, rowsDirty);
            pool.ReturnConnection(c1, cs);

            var c2 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var spid2 = Convert.ToInt32(await Scalar(c2, "SELECT @@SPID"));
            Assert.True(spid1 == spid2, $"HARNESS: the second rent got spid {spid2}, not {spid1}: not a reuse of the same physical connection, so nothing is proved");
            var after = (string)(await Scalar(c2, ReadBack))!;
            var rowsAfter = await RowsOf(c2, "SELECT TOP (20) object_id FROM sys.all_objects");
            _out.WriteLine($"{instance} next borrower (spid {spid2}): {after}; TOP 20 rows = {rowsAfter}");

            // Every state but the isolation level is the fresh-login value.
            static string NoIso(string s) => string.Join(";", s.Split(';').Where(p => !p.StartsWith("iso=", StringComparison.Ordinal)));
            Assert.Equal(NoIso(fresh), NoIso(after));
            Assert.Equal(20, rowsAfter);   // ROWCOUNT, read back as a row count

            // The isolation level SURVIVES SqlClient's reset (brief F3). This is the premise the session-safety prefix covers;
            // if a SqlClient upgrade ever resets it, this goes red and the remarks on SqlConnectionPoolService and
            // SqlSessionSafety must be updated, not this line deleted.
            Assert.StartsWith("iso=4;", after);

            // ...so both forms of the prefix SET a level on a reused session (critic C3a: BuildPrefix(false) used to set none).
            var rc = Convert.ToInt32(await Scalar(c2, SqlSessionSafety.BuildPrefix(readUncommitted: false) + "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID"));
            var ru = Convert.ToInt32(await Scalar(c2, SqlSessionSafety.DefaultPrefix + "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID"));
            _out.WriteLine($"{instance} BuildPrefix(false) -> {rc} (2 = READ COMMITTED); DefaultPrefix -> {ru} (1 = READ UNCOMMITTED)");
            Assert.Equal(2, rc);
            Assert.Equal(1, ru);
            pool.ReturnConnection(c2, cs);
            Assert.Equal(0, pool.TotalActiveConnections);
        }
    }

    [LiveFact(InstanceVar)]
    public async Task An_open_transaction_is_rolled_back_before_the_next_borrower_runs_anything()
    {
        foreach (var instance in Instances())
        {
            using var pool = NewPool();
            var cs = PoolString(instance);
            var resource = "sqlt-rt-" + Guid.NewGuid().ToString("N");

            var c1 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var spid = Convert.ToInt32(await Scalar(c1, "SELECT @@SPID"));
            await Scalar(c1, $"BEGIN TRAN; EXEC sp_getapplock @Resource = N'{resource}', @LockMode = N'Exclusive', @LockOwner = N'Transaction';");
            pool.ReturnConnection(c1, cs);

            // Critic C2: Close does NOT roll back a T-SQL transaction; logged, not asserted (the guarantee is the next reuse).
            var openAfterClose = await SideScalar(instance, $"SELECT open_transaction_count FROM sys.dm_exec_sessions WHERE session_id = {spid}");
            var locksAfterClose = await SideScalar(instance, $"SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_session_id = {spid}");
            _out.WriteLine($"{instance} spid {spid} after return, before re-rent: open_transaction_count={openAfterClose ?? "(gone)"}, app locks={locksAfterClose}");

            var c2 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var first = (string)(await Scalar(c2, "SELECT CONCAT(@@SPID, ':', @@TRANCOUNT)"))!;
            _out.WriteLine($"{instance} next borrower's first statement: spid:trancount = {first}");
            Assert.Equal($"{spid}:0", first);

            var granted = Convert.ToInt32(await SideScalar(instance,
                $"DECLARE @r int; BEGIN TRAN; EXEC @r = sp_getapplock @Resource = N'{resource}', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0; ROLLBACK; SELECT @r;"));
            _out.WriteLine($"{instance} a second session takes the same application lock: sp_getapplock = {granted} (>= 0 is granted)");
            Assert.True(granted >= 0, "the orphaned transaction's lock was still held after the next rent");
            pool.ReturnConnection(c2, cs);
        }
    }

    [LiveFact(InstanceVar)]
    public async Task A_session_killed_while_idle_gives_a_working_connection_or_a_clean_failure_never_a_hang()
    {
        foreach (var instance in Instances())
        {
            using var pool = NewPool();
            var cs = PoolString(instance);
            var c1 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var spid = Convert.ToInt32(await Scalar(c1, "SELECT @@SPID"));
            pool.ReturnConnection(c1, cs);
            await SideScalar(instance, $"KILL {spid}; SELECT 1;");

            string outcome;
            try
            {
                var c2 = (SqlConnection)await pool.GetConnectionAsync(cs).WaitAsync(TimeSpan.FromSeconds(30));
                try
                {
                    var got = await Scalar(c2, "SELECT CONCAT(@@SPID, ':ok')").WaitAsync(TimeSpan.FromSeconds(30));
                    outcome = "working connection, " + got;
                }
                catch (SqlException ex) { outcome = "clean failure on the first query: " + ex.Number + " " + ex.Message; }
                finally { pool.ReturnConnection(c2, cs); }
            }
            catch (SqlException ex) { outcome = "clean failure at the rent: " + ex.Number + " " + ex.Message; }
            catch (TimeoutException) { outcome = "HANG"; }
            _out.WriteLine($"{instance} killed spid {spid} while idle; next rent: {outcome}");
            Assert.NotEqual("HANG", outcome);
            Assert.Equal(0, pool.TotalActiveConnections);
        }
    }

    [LiveFact(InstanceVar)]
    public async Task A_rent_of_a_reused_connection_plus_one_query_is_one_round_trip()
    {
        foreach (var instance in Instances())
        {
            using var pool = NewPool();
            // The open exactly as GetConnectionAsync does it, with SqlClient's statistics switched on BEFORE the open, so
            // the open (and any reset it might send) is inside the count.
            pool.OpenOverrideForTests = async (s, ct) =>
            {
                var c = new SqlConnection(s) { StatisticsEnabled = true };
                await c.OpenAsync(ct);
                return c;
            };
            var cs = PoolString(instance);
            var c1 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var spid1 = Convert.ToInt32(await Scalar(c1, "SET LOCK_TIMEOUT 1234; SELECT @@SPID"));
            var firstStats = c1.RetrieveStatistics();
            pool.ReturnConnection(c1, cs);

            var c2 = (SqlConnection)await pool.GetConnectionAsync(cs);
            var row = (string)(await Scalar(c2, "SELECT CONCAT(@@SPID, ':', lock_timeout) FROM sys.dm_exec_sessions WHERE session_id = @@SPID"))!;
            var stats = c2.RetrieveStatistics();
            pool.ReturnConnection(c2, cs);
            _out.WriteLine($"{instance} first open + 2 queries: ServerRoundtrips={firstStats["ServerRoundtrips"]}; reused open + 1 query: ServerRoundtrips={stats["ServerRoundtrips"]}, spid:lock_timeout={row}");
            Assert.Equal($"{spid1}:-1", row);   // the same connection, and the borrower's LOCK_TIMEOUT was reset
            Assert.Equal(1L, Convert.ToInt64(stats["ServerRoundtrips"]));
        }
    }
}
