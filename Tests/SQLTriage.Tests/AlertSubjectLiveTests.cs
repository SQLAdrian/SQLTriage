/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Data;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// THE LIVE PROOF of the alert subject resolvers (lane findings-name-the-object, 2026-10-14), run through the real
/// <see cref="AlertSubjectResolver"/> and composed by the real <c>ComposeAlertMessage</c>. Skipped unless armed.
///
/// <para><b>INVOCATION.</b> <c>SQLTRIAGE_FNTO_LIVE_NEW2022=MSI\NEW2022</c>: needs the scratch database
/// <c>sqlt_fnto_scratch</c> with <c>dbo.HotRow (id 1)</c> and <c>dbo.DeadlockPair (ids 1, 2)</c> (lane evidence
/// <c>builder-dev/live/setup.sql</c>); the test makes ONE real blocking chain (a head idle in an open transaction, two
/// sessions waiting on it) and ONE real deadlock there, and writes nothing else. Never point it at a server where
/// writes are not allowed. <c>SQLTRIAGE_FNTO_LIVE_OLD2017=MSI\OLD2017</c>: READ-ONLY, the VLF resolver only. The test
/// pins no live number. Both rigs run this Windows login as sysadmin, so least-privilege behaviour is UNTESTED here.</para>
/// </summary>
public sealed class AlertSubjectLiveTests
{
    private readonly ITestOutputHelper _out;
    public AlertSubjectLiveTests(ITestOutputHelper output) => _out = output;

    private static ServerConnection Conn(string instance) => new()
    {
        Id = Guid.NewGuid().ToString(), ServerNames = instance, UseWindowsAuthentication = true,
        TrustServerCertificate = true, ConnectionTimeout = 10, IsEnabled = true,
    };

    private static AlertSubjectResolver Resolver() => new(
        async (cs, ct) => { var c = new SqlConnection(cs); await c.OpenAsync(ct); return ((IDbConnection)c, false); },
        (c, _, _) => c.Dispose(),
        NullLogger.Instance);

    private static string Scratch(string instance) => new SqlConnectionStringBuilder
    {
        DataSource = instance, InitialCatalog = "sqlt_fnto_scratch", IntegratedSecurity = true, TrustServerCertificate = true,
        ApplicationName = "fnto-live", Pooling = false, ConnectTimeout = 10,
    }.ConnectionString;

    private static async Task<int> SpidOf(SqlConnection c)
    {
        using var cmd = new SqlCommand("SELECT @@SPID", c);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private async Task<(AlertSubject? Subject, string Message, long Ms)> ResolveAndCompose(string alertId, string instance, double value)
    {
        var alert = AdaptiveTestHarness.ShippedAlert(alertId);
        var sw = Stopwatch.StartNew();
        var subject = await Resolver().ResolveAsync(alert, Conn(instance), instance);
        sw.Stop();
        var msg = AlertEvaluationService.ComposeAlertMessage(alert, instance, value, FiringBasis.Fixed(alert.Thresholds.Warning!.Value), "Warning", subject);
        _out.WriteLine($"[{alertId} on {instance}, resolved in {sw.ElapsedMilliseconds} ms] {msg}");
        return (subject, msg, sw.ElapsedMilliseconds);
    }

    [LiveFact("SQLTRIAGE_FNTO_LIVE_NEW2022")]
    public async Task Blocking_namesTheIdleHead_itsDatabase_theChain_andTheObject()
    {
        var instance = LiveFactAttribute.RequireArmed("SQLTRIAGE_FNTO_LIVE_NEW2022");
        await using var head = new SqlConnection(Scratch(instance));
        await head.OpenAsync();
        var headSpid = await SpidOf(head);
        var tran = head.BeginTransaction();
        using (var u = new SqlCommand("UPDATE dbo.HotRow SET v = v + 1 WHERE id = 1;", head, tran)) await u.ExecuteNonQueryAsync();
        // The head is now idle in an open transaction (P04's shape): no request row of its own.

        await using var w1 = new SqlConnection(Scratch(instance));
        await using var w2 = new SqlConnection(Scratch(instance));
        await w1.OpenAsync(); await w2.OpenAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var c1 = new SqlCommand("UPDATE dbo.HotRow SET v = v + 1 WHERE id = 1;", w1) { CommandTimeout = 60 };
        var c2 = new SqlCommand("SELECT v FROM dbo.HotRow WITH (UPDLOCK) WHERE id = 1;", w2) { CommandTimeout = 60 };
        var t1 = c1.ExecuteNonQueryAsync(cts.Token);
        var t2 = c2.ExecuteScalarAsync(cts.Token);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            var (s1, m1, ms1) = await ResolveAndCompose("blocked_sessions_count", instance, 2);
            var (s2, m2, ms2) = await ResolveAndCompose("blocking_process", instance, 3);
            Assert.NotNull(s1);
            Assert.StartsWith($"Head blocker SPID {headSpid} (sqlt_fnto_scratch) blocks ", s1!.Sentence);
            Assert.Contains("on sqlt_fnto_scratch.dbo.HotRow", s1.Sentence);
            Assert.Contains("What to do: ", m1);
            Assert.Equal(s1.Sentence.Split(", longest")[0], s2!.Sentence.Split(", longest")[0]);
            Assert.True(ms1 < 3500 && ms2 < 3500, $"resolver took {ms1} / {ms2} ms against a 3 s deadline");
        }
        finally
        {
            tran.Rollback();
            try { await Task.WhenAll(t1, t2); } catch { /* the waiters finish once the head rolls back */ }
            c1.Dispose(); c2.Dispose();
        }
    }

    [LiveFact("SQLTRIAGE_FNTO_LIVE_NEW2022")]
    public async Task Deadlock_namesTheObject_theVictim_andTheOtherSession_fromTheEventFile()
    {
        var instance = LiveFactAttribute.RequireArmed("SQLTRIAGE_FNTO_LIVE_NEW2022");
        await using var a = new SqlConnection(Scratch(instance));
        await using var b = new SqlConnection(Scratch(instance));
        await a.OpenAsync(); await b.OpenAsync();
        var spidA = await SpidOf(a); var spidB = await SpidOf(b);

        async Task Run(SqlConnection c, int first, int second, bool lowPriority)
        {
            var sql = (lowPriority ? "SET DEADLOCK_PRIORITY LOW; " : "")
                + $"BEGIN TRAN; UPDATE dbo.DeadlockPair SET v = v + 1 WHERE id = {first}; WAITFOR DELAY '00:00:02'; "
                + $"UPDATE dbo.DeadlockPair SET v = v + 1 WHERE id = {second}; COMMIT;";
            using var cmd = new SqlCommand(sql, c) { CommandTimeout = 30 };
            try { await cmd.ExecuteNonQueryAsync(); } catch (SqlException ex) when (ex.Number == 1205) { /* the victim */ }
        }
        await Task.WhenAll(Run(a, 1, 2, lowPriority: true), Run(b, 2, 1, lowPriority: false));

        // The event file is written asynchronously: poll the resolver (read-only) until it sees THIS deadlock.
        AlertSubject? s = null; string m = ""; long ms = 0;
        var until = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < until)
        {
            (s, m, ms) = await ResolveAndCompose("deadlock", instance, 1);
            if (s != null && s.Sentence.Contains($"SPID {spidA}") && s.Sentence.Contains($"SPID {spidB}")) break;
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        Assert.NotNull(s);
        Assert.Matches($@"^Last recorded deadlock \(\d\d:\d\d:\d\d UTC\) on sqlt_fnto_scratch\.dbo\.DeadlockPair: SPID {spidA} \(victim\) vs SPID {spidB}$", s!.Sentence);
        Assert.Contains("What to do: ", m);
        Assert.True(ms < 3500, $"resolver took {ms} ms against a 3 s deadline");

        // deadlock_rate shares the resolver (brief [C-10]).
        var (rate, _, _) = await ResolveAndCompose("deadlock_rate", instance, 1);
        Assert.Equal(s.Sentence, rate?.Sentence);
    }

    [LiveFact("SQLTRIAGE_FNTO_LIVE_OLD2017")]
    public async Task Vlf_namesTheWorstDatabases_readOnly()
    {
        var instance = LiveFactAttribute.RequireArmed("SQLTRIAGE_FNTO_LIVE_OLD2017");
        var (s, m, ms) = await ResolveAndCompose("vlf_count", instance, 1000);
        Assert.NotNull(s);
        Assert.StartsWith("Most VLFs: ", s!.Sentence);
        Assert.Contains("sqlt_load_logs ", s.Sentence);   // the simulator's log database (1560 VLFs on 10-14); no number pinned
        Assert.Contains("What to do: ", m);
        Assert.True(ms < 3500, $"resolver took {ms} ms against a 3 s deadline");
    }
}
