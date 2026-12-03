/* In the name of God, the Merciful, the Compassionate */

// "What hurts now" + Live Sessions under REAL blocking (lane live-pain-now, 2026-09-27). SEEDS STATE, so it runs
// ONLY against AG2 (the one instance where seeded state is allowed; OLD2017 and NEW2022 are watched by the live
// service), and it refuses any other target.
//
// Seed: connection A (Pooling=False) opens a transaction and takes an exclusive application lock
// (sp_getapplock, @LockOwner = 'Transaction'), then goes idle: a SLEEPING head blocker holding an open
// transaction. Connection B asks for the same lock and waits (LCK_M_X). Then it samples TWICE through the real
// PainNowService (6 s apart, past the 5 s shared-result window) and reads Live Sessions through
// SessionDataService, and asserts the head-blocker item and the head-blocker session row.
// Teardown (finally): A rolls back, B's wait ends, both connections close; then a fresh connection PROVES the
// teardown: no application lock with this resource name and no session with this program name remain.
//
// INERT in a normal run: LiveFactAttribute SKIPS it unless SQLTRIAGE_LPN_AG2_SEED_TARGET is set.
// INVOCATION (first run 2026-09-27, inside a slot-1 role=sql-probe window):
//   $env:SQLTRIAGE_LPN_AG2_SEED_TARGET = "lpc:MSI\AG2"
//   dotnet test Tests/SQLTriage.Tests -c Release --no-build --filter "FullyQualifiedName~SQLTriage.Tests.PainNowBlockingLiveTests."

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class PainNowBlockingLiveTests
{
    private const string TargetVar = "SQLTRIAGE_LPN_AG2_SEED_TARGET";
    private const string Resource = "sqltriage-live-pain-now-probe";
    private const string AppPrefix = "lpn-seed-";
    private readonly ITestOutputHelper _out;

    public PainNowBlockingLiveTests(ITestOutputHelper output) => _out = output;

    [LiveFact(TargetVar)]
    public async Task Live_a_sleeping_head_blocker_on_AG2_is_the_top_item_and_the_top_session()
    {
        var target = LiveFactAttribute.RequireArmed(TargetVar).Trim();
        target.EndsWith(@"\AG2", StringComparison.OrdinalIgnoreCase).Should().BeTrue(
            "this harness SEEDS blocking and may only ever run against AG2; refusing {0}", target);

        var a = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "blocker", mars: false));
        var b = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "blocked", mars: false));
        Task<object?>? waiter = null;
        try
        {
            await a.OpenAsync();
            await b.OpenAsync();
            int aSpid, bSpid;
            using (var q = new SqlCommand("SELECT @@SPID", a)) aSpid = Convert.ToInt32(await q.ExecuteScalarAsync());
            using (var q = new SqlCommand("SELECT @@SPID", b)) bSpid = Convert.ToInt32(await q.ExecuteScalarAsync());

            // A LANGUAGE batch (no parameters, a constant resource name), so dm_exec_input_buffer shows its text;
            // a parameterised command would arrive as an sp_executesql RPC and show the RPC name instead.
            using (var seed = new SqlCommand(
                "BEGIN TRAN; DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'" + Resource + "', @LockMode = 'Exclusive', @LockOwner = 'Transaction'; SELECT @r;", a))
            {
                Convert.ToInt32(await seed.ExecuteScalarAsync()).Should().BeGreaterThanOrEqualTo(0, "A must hold the lock");
            }

            var wait = new SqlCommand(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 60000; SELECT @r;", b)
            { CommandTimeout = 90 };
            wait.Parameters.AddWithValue("@res", Resource);
            waiter = wait.ExecuteScalarAsync();
            await Task.Delay(1500);
            _out.WriteLine($"[{target}] seeded: head blocker spid {aSpid} (sleeping, open transaction), blocked spid {bSpid}");

            var factory = new SessionsMarsLiveTests.FixedTargetFactory(SessionsMarsLiveTests.ConnectionString(target, AppPrefix + "reader", mars: false));
            var service = new PainNowService(factory, NullLogger<PainNowService>.Instance);

            var first = await service.GetAsync();
            await Task.Delay(6000);
            var second = await service.GetAsync();

            foreach (var (name, r) in new[] { ("sample 1", first), ("sample 2", second) })
            {
                _out.WriteLine($"[{target}] {name}: window={r.WindowSeconds?.ToString("0.0") ?? "-"} checked={string.Join(",", r.Checked)} warming={string.Join(",", r.WarmingUp)} notVisible={string.Join(",", r.NotVisible.Select(g => g.Signal + ":" + g.Reason))}");
                foreach (var item in r.Items)
                    _out.WriteLine($"[{target}]   {item.Severity} {item.Signal}: {item.Title} | {item.Value} | {item.Where} | {item.Detail}");
            }

            second.WindowSeconds.Should().NotBeNull().And.BeGreaterThan(5);
            var head = second.Items.Where(i => i.Signal == PainSignal.Blocking).Should()
                .ContainSingle(i => i.Title.StartsWith($"SPID {aSpid} ")).Subject;
            head.Title.Should().Be($"SPID {aSpid} is idle in an open transaction and blocks 1 session");
            head.Detail.Should().Contain("sp_getapplock");
            head.DrillHref.Should().Be("/sessions");

            var sessions = await new SessionDataService(factory).GetLiveSessionsAsync(topCount: 500);
            var aRow = sessions.Single(s => s.SPID == aSpid);
            var bRow = sessions.Single(s => s.SPID == bSpid);
            _out.WriteLine($"[{target}] sessions: A head={aRow.IsHeadBlocker} blocked={aRow.BlockedCount} tranAge={aRow.TranAgeSec} idle={aRow.IdleSec} buffer={aRow.InputBuffer}");
            _out.WriteLine($"[{target}] sessions: B blockedBy={bRow.BlockingSessionId} wait={bRow.WaitInfo}");
            aRow.IsHeadBlocker.Should().BeTrue();
            aRow.BlockedCount.Should().Be(1);
            aRow.ChainBlockedCount.Should().Be(1, "the real read annotates the chain count (fix round 2 C3)");
            aRow.TranAgeSec.Should().NotBeNull();
            aRow.InputBuffer.Should().Contain("sp_getapplock");
            bRow.BlockingSessionId.Should().Be(aSpid);
            SessionTriageOrder.Sort(sessions).First().SPID.Should().Be(aSpid, "the head blocker sorts first");
            sessions.First().SPID.Should().Be(aSpid, "the SQL ORDER BY states the same order");
        }
        finally
        {
            try
            {
                if (a.State == System.Data.ConnectionState.Open)
                {
                    using var rb = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK;", a);
                    await rb.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex) { _out.WriteLine("teardown rollback: " + ex.Message); }
            if (waiter != null)
            {
                try { _out.WriteLine($"teardown: B's lock request returned {await waiter}"); }
                catch (Exception ex) { _out.WriteLine("teardown: B's lock request ended with " + ex.Message); }
            }
            a.Dispose();
            b.Dispose();
        }

        // PROVE the teardown from a fresh connection.
        await Task.Delay(500);
        using var check = new SqlConnection(SessionsMarsLiveTests.ConnectionString(target, "lpn-teardown-check", mars: false));
        await check.OpenAsync();
        using var locks = new SqlCommand(
            "SELECT (SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND resource_description LIKE N'%' + @res + N'%'), "
            + "(SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name LIKE @app + N'%')", check);
        locks.Parameters.AddWithValue("@res", Resource);
        locks.Parameters.AddWithValue("@app", AppPrefix);
        using var rr = await locks.ExecuteReaderAsync();
        await rr.ReadAsync();
        var lockCount = Convert.ToInt32(rr.GetValue(0));
        var sessionCount = Convert.ToInt32(rr.GetValue(1));
        _out.WriteLine($"[{target}] teardown proof: application locks on '{Resource}' = {lockCount}; sessions named {AppPrefix}* = {sessionCount}");
        lockCount.Should().Be(0);
        sessionCount.Should().Be(0);
    }
}
