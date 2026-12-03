/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-bubbles, step 3, the busiest-statements member: the TQ acceptance (meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, "TQ acceptance" with critic rulings T12
/// and T17, Y-TQ1 point 8, Z-TQ1 point 5). ARMED ONLY (<see cref="LiveFactAttribute"/>).
/// <para>INVOCATION: armed by <c>SQLTRIAGE_LIVE_TOPQ</c>, a folder that holds <c>tq-ask.txt</c> (server=, tag=, expect=full or
/// nospills, log= the workload's log, hashes= the workload's statement hashes), written by the lane's run-live.sh (builder-tq3 scratch), which claims the instance
/// (tools/lanes/sql-instance.sh), starts the workload (workload.ps1: it creates tempdb.dbo.lt_tq3_w and the procedure
/// tempdb.dbo.lt_tq3_p, runs three CPU-burning statements of at least 20 ms at known rates, an OPTION (RECOMPILE) statement ad
/// hoc and in the procedure, and logs the server's SYSDATETIME() and the request's cpu_time per completed run), runs this test,
/// then stops the workload, which DROPS both objects. This class writes nothing on the server: it presses "last 1 min" through
/// the product's own reader (the probe, read A, a 60 s wait, read B, the details batch, a mode-3 plan press) and appends what
/// it measured (counts, costs, kinds; no statement text) to <c>tq-result.txt</c> in that folder.</para>
/// </summary>
public sealed class LiveTopQueriesLiveTests
{
    private const string Var = "SQLTRIAGE_LIVE_TOPQ";

    [LiveFact(Var)]
    public async Task TQ_acceptance_a_one_minute_press_counts_the_workload_within_5_percent()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        var ask = File.ReadAllLines(Path.Combine(folder, "tq-ask.txt"))
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var server = ask["server"];
        var tag = ask["tag"];
        bool noSpills = ask["expect"] == "nospills";
        var log = Path.Combine(folder, "tq-result.txt");
        void L(string s) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {tag} {s}{Environment.NewLine}");
        string Ms(LiveOwnCost? c) => c == null ? "not measured" : c.CpuMs.ToString(CultureInfo.InvariantCulture) + " ms CPU";

        var target = new ServerTarget(new ServerConnection { ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 10 }, server);
        var sampler = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance);
        var ct = CancellationToken.None;

        var probe = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Probe, ct);
        Assert.Equal(LiveReadStatus.Read, probe.Status);
        var p = probe.Probe!;
        L($"probe: dop {p.HasDop} grant {p.HasGrant} spills {p.HasSpills} entries {p.PlanEntries} confirm {LiveTopQueriesMath.NeedsConfirm(p.PlanEntries)}; {Ms(probe.Cost)}");
        Assert.True(LiveTopQueriesMath.Readable(p));
        Assert.Equal(!noSpills, p.HasSpills);                                 // T12: OLD2017 is the live no-spills shape

        var a = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Stats(p.HasSpills), ct);
        Assert.Equal(LiveReadStatus.Read, a.Status);
        await Task.Delay(TimeSpan.FromSeconds(60), ct);
        var b = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Stats(p.HasSpills, a.Snapshot!.ServerLocal), ct);   // gate ruling Q1: @since = A's local clock
        Assert.Equal(LiveReadStatus.Read, b.Status);
        var diff = LiveTopQueriesMath.Diff(a.Snapshot!, b.Snapshot!, p);
        var detail = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Detail(LiveTopQueriesMath.DetailHashes(diff)), ct);
        Assert.Equal(LiveReadStatus.Read, detail.Status);
        var result = LiveTopQueriesMath.Final(diff, detail.Details);
        L($"window {result.WindowSeconds:0.0} s ({result.FromLocal:HH:mm:ss.fff} to {result.ToLocal:HH:mm:ss.fff} server); A {a.Snapshot!.Hashes.Count} hashes {Ms(a.Cost)}; "
          + $"B {b.Snapshot!.Hashes.Count} hashes {Ms(b.Cost)}; details {detail.Details!.Count} rows {Ms(detail.Cost)}; measured {result.MeasuredCount}, "
          + $"not measured {result.NotMeasuredCount}, left the cache {result.LeftCache}, monitoring left out {result.MonitoringCount} ({result.MonitoringCpuMs:0.0} ms)");

        // The workload's own count of each statement between A's and B's server clocks (T17), and its CPU a run.
        var runs = File.ReadAllLines(ask["log"]).Select(l => l.Split('|')).Where(x => x.Length == 3)
            .Select(x => (Mark: x[0], At: DateTime.Parse(x[1], CultureInfo.InvariantCulture), Cpu: double.Parse(x[2], CultureInfo.InvariantCulture))).ToList();
        // The workload's own hashes (hashes.txt, read by the workload after its warm-up from the plan cache by its marks),
        // so a statement that is not in the details pool is still found, and what A and B held for it is logged.
        var hashes = File.ReadAllLines(ask["hashes"]).Select(l => l.Split('|')).Where(x => x.Length >= 2 && x[1].StartsWith("0x", StringComparison.Ordinal))
            .GroupBy(x => x[0]).ToDictionary(g => g.Key, g => Convert.ToUInt64(g.First()[1][2..], 16), StringComparer.Ordinal);
        string Held(LiveQsSnapshot snap, ulong h) => snap.Hashes.FirstOrDefault(x => x.QueryHash == h) is { } x
            ? $"plans {x.Plans} runs {x.Executions} oldest {x.MinCreated:HH:mm:ss.fff} newest {x.MaxCreated:HH:mm:ss.fff}" : "absent";
        foreach (var (mark, h) in hashes)
            L($"{mark} 0x{h:X16}: A {Held(a.Snapshot!, h)}; B {Held(b.Snapshot!, h)}; row {diff.Rows.FirstOrDefault(r => r.QueryHash == h)?.Kind.ToString() ?? "none"}");
        foreach (var mark in new[] { "s1", "s2", "s3" })
        {
            var inWindow = runs.Where(r => r.Mark == mark && r.At > result.FromLocal && r.At <= result.ToLocal).ToList();
            Assert.True(hashes.ContainsKey(mark), mark + ": the workload found no hash for it");
            var row = result.Rows.Single(r => r.QueryHash == hashes[mark]);
            Assert.Contains("lt-tq3-" + mark, row.Detail?.Text ?? "", StringComparison.Ordinal);   // the details batch read its text
            L($"{mark}: database {row.Detail?.DatabaseName ?? "null"}");
            Assert.False(string.IsNullOrEmpty(row.Detail?.DatabaseName), mark + ": TQ-28, an ad hoc statement names its database from the plan's dbid attribute");
            double panelCpu = row.CpuMs / Math.Max(1, row.Executions), workCpu = inWindow.Count == 0 ? 0 : inWindow.Average(r => r.Cpu);
            L($"{mark}: kind {row.Kind}, panel runs {row.Executions}, workload runs {inWindow.Count}; CPU a run panel {panelCpu:0.0} ms, workload {workCpu:0.0} ms; "
              + $"DOP a run {row.DopPerRun?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a"}, grant a run {row.GrantKbPerRun?.ToString("0", CultureInfo.InvariantCulture) ?? "n/a"} KB, spills {row.Spills?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
            Assert.Equal(LiveTopKind.Measured, row.Kind);
            Assert.True(inWindow.Count >= 20, $"{mark}: the workload ran only {inWindow.Count} times in the window");
            Assert.True(Math.Abs(row.Executions - inWindow.Count) <= Math.Max(1, 0.05 * inWindow.Count), $"{mark}: panel {row.Executions} runs, workload {inWindow.Count}");
            Assert.True(workCpu >= 20, $"{mark}: the workload statement burned {workCpu:0.0} ms, under the 20 ms T17 asks for");
            Assert.InRange(panelCpu, workCpu * 0.8, workCpu * 1.2);
            Assert.NotNull(row.DopPerRun);                                    // T12: DOP and the grant show numbers on both servers
            Assert.NotNull(row.GrantKbPerRun);
            if (noSpills) Assert.Null(row.Spills); else Assert.NotNull(row.Spills);
        }
        if (noSpills)
        {
            var shape = LiveCardText.TopQueries(new LiveTopQueriesView(LiveTopPhase.Done, 60, p, Result: result), LiveTopSort.Cpu);
            var spills = shape.Columns.ToList().IndexOf("Spills") - 1;
            Assert.All(shape.Rows.Where(r => r.Cells[^1] != LiveCardText.TopQueriesNotMeasured), r => Assert.Equal(LiveCardText.NotOnThisVersion, r.Cells[spills]));
        }

        // TQ-17 (Y-TQ1 point 8): the OPTION (RECOMPILE) statements (in the procedure about 120 times in the window, ad hoc about
        // 60) keep at most one row each, moved to their last run: neither shows its real count.
        var proc = runs.Count(r => r.Mark == "p1" && r.At > result.FromLocal && r.At <= result.ToLocal);
        var procRow = hashes.TryGetValue("p1", out var ph) ? diff.Rows.FirstOrDefault(r => r.QueryHash == ph) : null;
        var adhoc = runs.Count(r => r.Mark == "r1" && r.At > result.FromLocal && r.At <= result.ToLocal);
        var adhocRow = hashes.TryGetValue("r1", out var rh) ? diff.Rows.FirstOrDefault(r => r.QueryHash == rh) : null;
        L($"TQ-17: procedure statement ran {proc} times in the window, its row {(procRow == null ? "absent" : procRow.Kind + ", runs " + procRow.Executions)}; "
          + $"ad hoc statement ran {adhoc} times, its row {(adhocRow == null ? "absent" : adhocRow.Kind + ", runs " + adhocRow.Executions)}");
        Assert.True(proc >= 100, $"the RECOMPILE statement ran only {proc} times in the window");
        // What the live runs showed (ht-4 OLD2017): a RECOMPILE statement's row may be absent from A and present in B with its
        // last run only, so it reads as compiled during the window with 1 run; never as its real count.
        static bool LastRunOnly(LiveTopRow? r) => r == null || r.Kind == LiveTopKind.NotMeasured || (r.CompiledInWindow && r.Executions <= 2);
        Assert.True(LastRunOnly(procRow), $"the RECOMPILE statement in the procedure was measured: {procRow?.Kind}, {procRow?.Executions} runs");
        Assert.True(LastRunOnly(adhocRow), $"the ad hoc RECOMPILE statement was measured: {adhocRow?.Kind}, {adhocRow?.Executions} runs");

        // T4: the panel's plan press opens the right statement's plan (mode 3).
        var s1 = result.Rows.Single(r => r.Detail?.Text?.Contains("lt-tq3-s1", StringComparison.Ordinal) == true).Detail!;
        var plan = await sampler.ReadCardAsync(target, LiveCardAsk.ForTopQuery(s1)!, ct);
        var only = Assert.Single(plan.Plans);
        L($"plan press: part {only.Part}, statuses {plan.Live}/{plan.Cached}, names lt-tq3-s1 {only.PlanXml.Contains("lt-tq3-s1", StringComparison.Ordinal)}; {Ms(plan.Cost)}");
        Assert.Equal((byte)3, only.Part);
        Assert.Contains("lt-tq3-s1", only.PlanXml, StringComparison.Ordinal);
        L("PASS");
    }
}

/// <summary>
/// Gate ruling Q7 (row TQ-11 live): the sampler's refusal catch through the PRODUCT's own reader, as a login with no VIEW
/// SERVER STATE. ARMED ONLY, by the same <c>SQLTRIAGE_LIVE_TOPQ</c> folder (its <c>tq-ask.txt</c> server= and tag=; the
/// instance claimed by the lane's script). Its own class, so a run can arm it without the workload LiveTopQueriesLiveTests
/// needs. It WRITES one thing on the server: a throwaway SQL login with CONNECT only (a random name and password, CHECK_POLICY
/// OFF), created at the start and dropped in its finally after the pools are cleared; it fails when the instance takes no
/// SQL logins (IsIntegratedSecurityOnly 1). It appends what it saw to <c>tq-result.txt</c>.
/// </summary>
public sealed class LiveTopQueriesRefusalLiveTests
{
    private const string Var = "SQLTRIAGE_LIVE_TOPQ";

    [LiveFact(Var)]
    public async Task TQ11_live_a_login_without_VIEW_SERVER_STATE_reads_permission_not_a_thrown_read()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        var ask = File.ReadAllLines(Path.Combine(folder, "tq-ask.txt"))
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var server = ask["server"];
        var tag = ask["tag"];
        var log = Path.Combine(folder, "tq-result.txt");
        void L(string s) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {tag} refusal: {s}{Environment.NewLine}");

        var login = "lt_tq_q7_" + Guid.NewGuid().ToString("N")[..8];
        var password = Guid.NewGuid().ToString("N") + "aA1!";
        var adminCs = new SqlConnectionStringBuilder { DataSource = server, InitialCatalog = "master", IntegratedSecurity = true, TrustServerCertificate = true, Pooling = false, ApplicationName = "LtTqQ7Admin" }.ConnectionString;
        await using var admin = new SqlConnection(adminCs);
        await admin.OpenAsync();
        async Task<object?> Scalar(string sql) { await using var k = admin.CreateCommand(); k.CommandText = sql; return await k.ExecuteScalarAsync(); }
        Assert.Equal(0, Convert.ToInt32(await Scalar("SELECT CONVERT(int, SERVERPROPERTY('IsIntegratedSecurityOnly'))"), CultureInfo.InvariantCulture));
        await Scalar($"CREATE LOGIN [{login}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF;");
        try
        {
            var conn = new ServerConnection { ServerNames = server, UseWindowsAuthentication = false, AuthenticationType = AuthenticationTypes.SqlServer, Username = login, TrustServerCertificate = true, ConnectionTimeout = 10 };
            conn.SetPassword(password);
            var target = new ServerTarget(conn, server);
            var sampler = new LiveSessionSampler(NullLogger<LiveSessionSampler>.Instance);
            var probe = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Probe, CancellationToken.None);
            L($"probe status {probe.Status}, entries {probe.Probe?.PlanEntries?.ToString(CultureInfo.InvariantCulture) ?? "null"}, entries status {probe.Probe?.EntriesStatus}");
            Assert.Equal(LiveReadStatus.Read, probe.Status);
            Assert.Equal(LiveReadStatus.Failed, probe.Probe!.EntriesStatus);   // row TQ-25's producer shape, live
            Assert.Null(probe.Probe.PlanEntries);
            var a = await sampler.ReadQueryStatsAsync(target, LiveQsAsk.Stats(probe.Probe.HasSpills), CancellationToken.None);
            L($"read A status {a.Status}, refused {ReferenceEquals(a, LiveQsResult.Refused)}");
            Assert.Same(LiveQsResult.Refused, a);                               // Msg 300 caught, never thrown (Y-TQ1 point 2)
            L("PASS");
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Scalar($"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];");
            L($"login dropped: {(await Scalar($"SELECT SUSER_ID(N'{login}')") is null or DBNull ? "yes" : "NO")}");
        }
    }
}
