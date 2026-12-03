/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G, small-build gate step C2-12 (b), LIVE and READ-ONLY on the
/// default instance `.`.
///
/// <para>INVOCATION: armed by <c>SQLTRIAGE_OWN_IMPACT_LIVE</c> = a scratch folder (the log, the JSON and the scratch store go
/// there; never the live install's folder). Unarmed it SKIPS (<see cref="LiveFactAttribute"/>; census
/// LiveHarnessArmingIlCensusTests). Windows auth, database master; the sampler only reads DMVs (OwnImpactSql), nothing is
/// written to the server.</para>
///
/// <para>The BUILT <see cref="OwnImpactCollectorService"/> samples `.` every 10 s for 5 minutes into a store under the armed
/// folder (dbPath:). Its hour seam (<c>HourClockForTests</c>, C1-19) places the run at hh:00:30 of its own hour and moves the
/// LAST sample one hour on, which closes that hour. Expected ONE row: status measured, partial 1 (5 minutes is under 3300 s),
/// covered_seconds within 20 s of the run, method_cpu_ms &gt; 0 (the sampler's own held session), and computer_cpu_ms &gt;
/// process_cpu_ms (the live service's sessions on `.` are this computer's and another process's: row S14 observed). The
/// evidence keeps the row and the store's bytes before and after (I6).</para>
///
/// <para>GR-1 (row SB9-g): <c>SQLTRIAGE_OWN_IMPACT_LIVE_SECONDS</c> sets the run's length in seconds (default 300, at most
/// 3900; not a number or under 60 reads as 300). The run starts at hh:00:30, or earlier when it is longer than 3560 s, so its
/// last regular sample lands at about hh:59:50: a run over 3590 s first closes a warm-up hour (logged) and then covers a full
/// hour (about 3590 s, not partial). The log and the JSON give method_cpu_ms extrapolated to CPU-seconds a day
/// (method_cpu_ms / 1000 x 86400 / covered_seconds); the bar is under 60. The test records it and does not judge it.</para>
/// </summary>
public sealed class OwnImpactLiveTests : IDisposable
{
    private const string Var = "SQLTRIAGE_OWN_IMPACT_LIVE";
    private const string Server = ".";
    private const string SecondsVar = "SQLTRIAGE_OWN_IMPACT_LIVE_SECONDS";
    private const int DefaultSeconds = 300;
    private const int MaxSeconds = 3900;
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    /// <summary>GR-1: the run's length from <see cref="SecondsVar"/>: default 300, at most 3900.</summary>
    internal static TimeSpan RunLength(string? value)
    {
        if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds < 60)
            seconds = DefaultSeconds;
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxSeconds));
    }

    private readonly ITestOutputHelper _out;
    private readonly List<IDisposable> _owned = new();
    private string _logPath = "";

    public OwnImpactLiveTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
    }

    private void L(string s)
    {
        _out.WriteLine(s);
        if (_logPath.Length > 0) File.AppendAllText(_logPath, s + Environment.NewLine);
    }

    private static long Bytes(string db) =>
        (File.Exists(db) ? new FileInfo(db).Length : 0) + (File.Exists(db + "-wal") ? new FileInfo(db + "-wal").Length : 0);

    [LiveFact(Var)]
    public async Task Dot_five_minutes_of_samples_write_one_measured_partial_hour_row()
    {
        var folder = LiveFactAttribute.RequireArmed(Var);
        var Run = RunLength(Environment.GetEnvironmentVariable(SecondsVar));
        Assert.False(folder.StartsWith(@"C:\SQLTriage-Service", StringComparison.OrdinalIgnoreCase), "refused: the live install's folder");
        Directory.CreateDirectory(folder);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        _logPath = Path.Combine(folder, $"own-impact-live-dot-{stamp}.txt");
        var db = Path.Combine(folder, $"governance-history-own-impact-{stamp}.db");
        L($"=== {Server} {DateTime.UtcNow:o} store {db} pid {Environment.ProcessId} host {Environment.MachineName} run {Run.TotalSeconds:F0} s");

        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: db);
        _owned.Add(store);
        var bytesBefore = Bytes(db);
        var manager = new ServerConnectionManager(NullLogger<ServerConnectionManager>.Instance, seats: null,
            connectionsFilePath: Path.Combine(folder, $"sc-{Guid.NewGuid():N}.json"));
        var svc = new OwnImpactCollectorService(NullLogger<OwnImpactCollectorService>.Instance, manager, store);
        _owned.Add(svc);
        var conn = new ServerConnection { ServerNames = Server, UseWindowsAuthentication = true, TrustServerCertificate = true, ConnectionTimeout = 10 };

        TimeSpan? shift = null;
        var closing = false;
        var startOffset = Math.Min(30, 3590 - (int)Run.TotalSeconds);   // GR-1: the last regular sample near hh:59:50
        svc.HourClockForTests = t =>
        {
            shift ??= OwnImpactMath.HourStart(t).AddSeconds(startOffset) - t;
            return t + shift.Value + (closing ? TimeSpan.FromHours(1) : TimeSpan.Zero);
        };

        var sw = Stopwatch.StartNew();
        var k = 0;
        var warmup = new List<OwnImpactHourRow>();
        var failedAttempts = 0;
        for (; sw.Elapsed <= Run; k++)
        {
            var o = await svc.CollectServerAsync(conn, Server, CancellationToken.None);
            L($"sample {k} at {sw.Elapsed.TotalSeconds:F1} s: attempted {o.Attempted}, good {o.Good}, reason {o.Reason ?? "none"}, closed {o.Closed.Count}");
            // The default 300 s run needs every sample good. The GR-1 hour (run1, 2026-11-24) met one SQL timeout (-2) on a busy
            // shared `.` at 720 s; the product handles that by design (C2-08: a 60 s wait, the window not covered), so an hour run
            // tolerates up to 1 failed attempt in 50 and widens the covered bound by 70 s for each (SB-3).
            if (!o.Good)
            {
                Assert.True(Run.TotalSeconds > 300, $"sample {k} failed: {o.Reason}");
                if (o.Attempted) failedAttempts++;
                Assert.True(failedAttempts <= Math.Max(1, (k + 1) / 50), $"sample {k} failed: {o.Reason} ({failedAttempts} failed attempts)");
            }
            if (o.Closed.Count > 0)
            {
                Assert.True(startOffset < 0, $"sample {k} closed an hour in a run that starts inside its hour");
                warmup.AddRange(o.Closed);
                foreach (var w in o.Closed) L("warm-up hour closed " + JsonSerializer.Serialize(w));
            }
            var due = Every * (k + 1);
            if (due > sw.Elapsed) await Task.Delay(due - sw.Elapsed);
        }
        closing = true;
        var last = await svc.CollectServerAsync(conn, Server, CancellationToken.None);
        L($"closing sample {k} at {sw.Elapsed.TotalSeconds:F1} s: good {last.Good}, closed {last.Closed.Count}");
        var row = Assert.Single(last.Closed);

        var read = store.TryGetOwnImpactHours(Server, row.HourUtc, row.HourUtc);
        Assert.False(read.CouldNotRead);
        var stored = Assert.Single(read.Value);
        Assert.Equal(row, stored);
        var bytesAfter = Bytes(db);
        L("row " + JsonSerializer.Serialize(stored));
        L($"share at least {OwnImpactMath.SharePercent(stored):F4}% (this computer over SQL Server's process CPU); "
          + $"store bytes {bytesBefore} -> {bytesAfter} (db + wal)");
        double? methodCpuSecondsPerDay = stored.MethodCpuMs is { } m && stored.CoveredSeconds > 0
            ? m / 1000.0 * 86400.0 / stored.CoveredSeconds : null;
        L($"GR-1: method_cpu_ms {stored.MethodCpuMs} over {stored.CoveredSeconds} s covered = {methodCpuSecondsPerDay:F2} CPU-s a day "
          + $"extrapolated (bar: under 60); machine at least {OwnImpactMath.MachinePercent(stored.ComputerCpuMs, stored.ServerCpuCount, stored.CoveredSeconds):F4}% "
          + $"of {stored.ServerCpuCount} CPUs; warm-up hours closed {warmup.Count}; failed attempts {failedAttempts}");
        File.WriteAllText(Path.Combine(folder, $"own-impact-live-dot-{stamp}.json"), JsonSerializer.Serialize(new
        {
            server = Server, pid = Environment.ProcessId, host = Environment.MachineName, samples = k, runSeconds = sw.Elapsed.TotalSeconds,
            row = stored, sharePercentFloor = OwnImpactMath.SharePercent(stored), storeBytesBefore = bytesBefore, storeBytesAfter = bytesAfter,
            methodCpuSecondsPerDay, warmupRows = warmup, failedAttempts,
        }, new JsonSerializerOptions { WriteIndented = true }));

        Assert.Equal(OwnImpactMath.Measured, stored.Status);
        var expectedCovered = Math.Min((int)Run.TotalSeconds, 3590);
        Assert.InRange(stored.CoveredSeconds, expectedCovered - 20 - 70 * failedAttempts, expectedCovered + 20);
        Assert.Equal(stored.CoveredSeconds < OwnImpactMath.PartialBelowSeconds, stored.Partial);   // the default 300 s run is partial
        Assert.True(stored.MethodCpuMs > 0, $"method_cpu_ms {stored.MethodCpuMs}: the sampler's held session counted nothing");
        Assert.True(stored.ComputerCpuMs > stored.ProcessCpuMs,
            $"computer {stored.ComputerCpuMs} ms is not above process {stored.ProcessCpuMs} ms: the live service's sessions on `.` were not seen as this computer's");
        Assert.Equal(OwnImpactMath.StateNormal, stored.StateAfter);
        L($"=== {Server} PASS");
    }
}
