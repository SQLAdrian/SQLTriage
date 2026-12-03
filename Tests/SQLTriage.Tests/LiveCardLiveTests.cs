/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.QueryContext;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-sessions-timeline-bubbles (step 3), premise Q3 (meta
/// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, section 3): the card's Query Store read
/// goes through <see cref="QueryStoreRuntimeStatsReader.ReadAsync"/> with a database id and the query hash as the sampler
/// variable names a folder that holds <c>q3-ask.txt</c>, written by the lane's Q3 script, which creates the probe database,
/// runs one statement under two plans, flushes Query Store, runs this test, and DROPS the database in the same script.
/// This class creates no database and writes nothing on the server: it only reads, and appends what it read (counts,
/// states, plan ids, elapsed times; no statement text) to <c>q3-result.txt</c> in that folder.
/// </summary>
public sealed class LiveCardLiveTests
{
    private const string Var = "SQLTRIAGE_LIVE_CARD_QS";

    [LiveFact(Var)]
    public async Task Q3_the_card_reads_Query_Store_through_the_shared_reader()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        var ask = File.ReadAllLines(Path.Combine(folder, "q3-ask.txt"))
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var server = ask["server"];
        var dbId = int.Parse(ask["db"], CultureInfo.InvariantCulture);
        var hash = ask["hash"];
        var expect = ask["expect"];
        int reads = ask.TryGetValue("reads", out var n) ? int.Parse(n, CultureInfo.InvariantCulture) : 10;
        var log = Path.Combine(folder, "q3-result.txt");
        void L(string s) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");

        var conn = new ServerConnection { ServerNames = server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 10 };
        var reader = new QueryStoreRuntimeStatsReader();
        var elapsed = new List<double>();
        QueryStoreTrendResult? last = null;
        for (int i = 0; i < reads; i++)
        {
            var sw = Stopwatch.StartNew();
            last = await reader.ReadAsync(conn, server, QueryStoreTrendWindow.EndingAt(DateTimeOffset.UtcNow), new[] { (dbId, hash) }, CancellationToken.None);
            sw.Stop();
            elapsed.Add(sw.Elapsed.TotalMilliseconds);
        }
        var (db, q) = last!.For(dbId, hash);
        Assert.NotNull(db);
        L($"Q3 {ask["tag"]} expect={expect} db={dbId} hash={hash}: state {db!.State}, capture {db.CaptureMode}, interval {db.IntervalMinutes} min, "
          + $"truncated {db.Truncated}, error {(db.Error == null ? "none" : "present")}; intervals {q?.Intervals.Count ?? -1}, "
          + $"executions {q?.Intervals.Sum(x => x.Executions) ?? -1}, plans {q?.Plans.Count ?? -1} "
          + $"[{string.Join(", ", q?.Plans.Select(p => p.PlanId.ToString(CultureInfo.InvariantCulture) + " first " + p.FirstStartUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture)) ?? Array.Empty<string>())}], "
          + $"new-plan marks {q?.Intervals.Sum(x => x.NewPlanIds.Count) ?? -1}; reads {reads}, mean elapsed "
          + $"{elapsed.Average().ToString("0.0", CultureInfo.InvariantCulture)} ms (first {elapsed[0].ToString("0.0", CultureInfo.InvariantCulture)} ms), "
          + $"median {elapsed.OrderBy(x => x).ElementAt(elapsed.Count / 2).ToString("0.0", CultureInfo.InvariantCulture)} ms");
        if (expect == "on")
        {
            Assert.Equal(QueryStoreDbState.ReadWrite, db.State);
            Assert.NotNull(q);
            Assert.False(q!.NoHistory, "Query Store returned no interval for the probe statement");
            Assert.True(q.Plans.Count >= 2, $"expected two plans, got {q.Plans.Count}");
        }
        else
        {
            Assert.Equal(QueryStoreDbState.Off, db.State);
            Assert.Null(q);
        }
    }
}
