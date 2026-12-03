/* In the name of God, the Merciful, the Compassionate */

// INV-S1 live proof (lane live-pain-now, 2026-09-27): the Live Sessions query returns ONE row per session_id
// while a MARS session really holds two requests, read through the APP's own reader code
// (SessionDataService.GetLiveSessionsAsync), not a replay of its SQL.
//
// INERT in a normal run: LiveFactAttribute SKIPS it unless SQLTRIAGE_LPN_READONLY_TARGETS is set.
//
// INVOCATION (first run 2026-09-27, inside a slot-1 role=sql-probe window):
//   $env:SQLTRIAGE_LPN_READONLY_TARGETS = "lpc:MSI\OLD2017,lpc:MSI\NEW2022"
//   dotnet test Tests/SQLTriage.Tests -c Release --no-build --filter "FullyQualifiedName~SQLTriage.Tests.SessionsMarsLiveTests."
//
// READ-ONLY. The MARS connection opens two readers over sys.all_objects CROSS JOIN sys.all_objects (the
// review probe's pattern, sessions-probe.ps1:218-234), reads one row of each, then cancels and closes both.
// It takes no lock, opens no transaction and writes nothing, so it is allowed on OLD2017 and NEW2022,
// which the live service watches. Connections are Pooling=False so nothing outlives the test.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class SessionsMarsLiveTests
{
    private const string TargetsVar = "SQLTRIAGE_LPN_READONLY_TARGETS";
    private readonly ITestOutputHelper _out;

    public SessionsMarsLiveTests(ITestOutputHelper output) => _out = output;

    internal static string ConnectionString(string target, string app, bool mars) =>
        $"Data Source={target};Initial Catalog=master;Integrated Security=SSPI;TrustServerCertificate=True;"
        + $"Pooling=False;Connect Timeout=10;Application Name={app};MultipleActiveResultSets={mars}";

    /// <summary>A factory that hands SessionDataService an UNOPENED connection to one named instance.</summary>
    internal sealed class FixedTargetFactory : IDbConnectionFactory
    {
        private readonly string _cs;
        public FixedTargetFactory(string cs) => _cs = cs;
        public string DataSourceType => "SqlServer";
        public IDbConnection CreateConnection() => new SqlConnection(_cs);
        public async Task<IDbConnection> CreateConnectionAsync()
        {
            var c = new SqlConnection(_cs);
            await c.OpenAsync();
            return c;
        }
    }

    [LiveFact(TargetsVar)]
    public async Task Live_a_MARS_session_with_two_requests_is_one_row_through_the_apps_reader()
    {
        var targets = LiveFactAttribute.RequireArmed(TargetsVar)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        targets.Should().NotBeEmpty();

        foreach (var target in targets)
        {
            const string big = "SELECT a.object_id AS a1, b.object_id AS b1 FROM sys.all_objects a CROSS JOIN sys.all_objects b";
            using var mars = new SqlConnection(ConnectionString(target, "lpn-mars-probe", mars: true));
            await mars.OpenAsync();
            int marsSpid;
            using (var q = new SqlCommand("SELECT @@SPID", mars)) marsSpid = Convert.ToInt32(await q.ExecuteScalarAsync());

            var c1 = new SqlCommand(big, mars);
            var r1 = await c1.ExecuteReaderAsync();
            await r1.ReadAsync();
            var c2 = new SqlCommand(big, mars);
            var r2 = await c2.ExecuteReaderAsync();
            await r2.ReadAsync();
            try
            {
                await Task.Delay(800);

                // PRECONDITION: the scenario is real on this instance, or the one-row assertion proves nothing.
                int requestRows;
                using (var plain = new SqlConnection(ConnectionString(target, "lpn-mars-check", mars: false)))
                {
                    await plain.OpenAsync();
                    using var q = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @s", plain);
                    q.Parameters.AddWithValue("@s", marsSpid);
                    requestRows = Convert.ToInt32(await q.ExecuteScalarAsync());
                }
                _out.WriteLine($"[{target}] MARS spid {marsSpid}: dm_exec_requests rows = {requestRows}");
                requestRows.Should().BeGreaterThanOrEqualTo(2, "the MARS session must hold two requests for this test to measure anything");

                var service = new SessionDataService(new FixedTargetFactory(ConnectionString(target, "lpn-sessions-reader", mars: false)));
                var sessions = await service.GetLiveSessionsAsync(topCount: 500);

                var mine = sessions.Where(s => s.SPID == marsSpid).ToList();
                var repeated = sessions.GroupBy(s => s.SPID).Where(g => g.Count() > 1).Select(g => $"{g.Key}x{g.Count()}").ToList();
                _out.WriteLine($"[{target}] app reader rows = {sessions.Count}; rows for MARS spid = {mine.Count}; repeated SPIDs = {(repeated.Count == 0 ? "none" : string.Join(",", repeated))}");
                foreach (var s in sessions.Take(5))
                    _out.WriteLine($"[{target}]   spid {s.SPID} status={s.SessionStatus} req={s.RequestStatus ?? "-"} logicalReads={s.LogicalReads} physicalReads={s.PhysicalReads} memKB={s.MemoryUsageKB} head={s.IsHeadBlocker} wait={s.WaitInfo ?? "-"}");

                mine.Should().HaveCount(1, "INV-S1: one row per session_id");
                repeated.Should().BeEmpty();
                var layout = SessionBubbleLayout.Compute(sessions);
                layout.Sessions.Should().HaveCount(sessions.Count);
            }
            finally
            {
                try { c1.Cancel(); } catch { }
                try { r1.Close(); } catch { }
                try { c2.Cancel(); } catch { }
                try { r2.Close(); } catch { }
                c1.Dispose();
                c2.Dispose();
            }
        }
    }
}
