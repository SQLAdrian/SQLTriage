/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G: the governor's rows (meta
/// Pure where it can be: each finished hour is an <see cref="OwnImpactHourRow"/> built here with a known share of SQL Server's
/// process CPU and a known share of the machine; the store is a scratch governance-history.db where a row needs one.
/// </summary>
public sealed class OwnImpactGovernorTests : IDisposable
{
    private const string Srv = "SRV";
    private static readonly DateTime H13 = new(2026, 11, 24, 13, 0, 0, DateTimeKind.Utc);

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oig-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = new();

    public OwnImpactGovernorTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var o in _owned) { try { o.Dispose(); } catch { /* best effort */ } }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Lines : ILogger<OwnImpactGovernor>
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => All.Enqueue((logLevel, formatter(state, exception)));
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static OwnImpactGovernor Governor(IConfiguration? configuration = null, ILogger<OwnImpactGovernor>? log = null,
        HistoricalPerformanceService? store = null, AlertDefinitionService? definitions = null) =>
        new(log ?? NullLogger<OwnImpactGovernor>.Instance, configuration, store, definitions);

    /// <summary>A finished, measured hour whose this-computer floor is <paramref name="share"/>% of SQL Server's process CPU
    /// and <paramref name="machine"/>% of a 4-core machine over <paramref name="covered"/> seconds (null machine: no CPU
    /// count was read, SB11-g).</summary>
    private static OwnImpactHourRow Hour(DateTime hourUtc, double share, double? machine, int covered = 3600, bool partial = false,
        string status = "measured")
    {
        const int cpus = 4;
        var computer = (long)Math.Round((machine ?? 1.0) / 100.0 * cpus * covered * 1000.0);
        var serverProcess = (long)Math.Round(computer * 100.0 / share);
        var measured = OwnImpactMath.IsMeasured(status);
        return new OwnImpactHourRow(Srv, hourUtc, status, "service 1", 360, covered, partial, OwnImpactMath.StateNormal,
            measured ? computer : null, measured ? computer : null, measured ? computer : null, measured ? 10 : null,
            measured ? serverProcess : null, measured ? serverProcess : null, null, null, null, null, null, null,
            measured ? "[]" : null, machine is null ? null : cpus);
    }

    // ── SB-11: the ceiling needs BOTH figures; release on EITHER ──────────────────────────────────────────────────────────────

    /// <summary>SB11-a..f and h: share and machine against the 5% / 1% bars, from the state before.</summary>
    [Theory]
    [InlineData("SB11-a", 12.3, 0.06, false, "1", "normal")]   // the idle `.` case of live step (b)
    [InlineData("SB11-b", 6.0, 1.2, false, "1", "slowed")]     // over: warn + safe slow-down
    [InlineData("SB11-c", 6.0, 0.9, false, "1", "normal")]
    [InlineData("SB11-d", 4.5, 0.7, true, "1", "normal")]      // released: machine under 0.8
    [InlineData("SB11-e", 3.9, 2.0, true, "1", "normal")]      // released: share under 4
    [InlineData("SB11-f", 4.5, 0.9, true, "1", "slowed")]      // both at or over 80% of their bar: stays
    [InlineData("SB11-h", 6.0, 0.06, false, "0", "slowed")]    // MinMachinePercent 0: the machine bar is off
    [InlineData("S11d", 5.0, 2.0, false, "1", "normal")]       // FR-6: the share must be MORE THAN the ceiling (1730 option text)
    [InlineData("S11e", 5.01, 1.0, false, "1", "slowed")]      // FR-6: the machine needs AT LEAST its bar (0240 option text)
    [InlineData("S11f", 5.01, 0.99, false, "1", "normal")]     // FR-6: just under the machine bar
    public void SB11_the_ceiling_needs_both_figures_and_release_needs_either(string row, double share, double machine, bool startSlowed,
        string minMachine, string expected)
    {
        var g = Governor(Config(("OwnImpact:MinMachinePercent", minMachine)));
        if (startSlowed) Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(-1), 6.0, 2.0)));
        Assert.True(expected == g.Decide(Srv, Hour(H13, share, machine)), row);
        Assert.Equal(expected == OwnImpactMath.StateSlowed, g.IsSlowed(Srv));
    }

    /// <summary>SB11-g / R12: with no CPU count the machine figure is unknown and the server is never flagged.</summary>
    [Fact]
    public void SB11_g_no_cpu_count_is_never_flagged()
    {
        var g = Governor();
        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13, 6.0, null)));
        Assert.False(g.WasSlowedAt(Srv, H13));
    }

    /// <summary>SB11-i: the machine capacity is cores x COVERED seconds, not 3600: 1.02% of 4 cores over 3400 s is over the 1%
    /// bar, though the same CPU over 3600 s would be 0.96%.</summary>
    [Fact]
    public void SB11_i_the_machine_share_uses_the_covered_seconds()
    {
        var row = Hour(H13, 6.0, 1.02, covered: 3400);
        Assert.InRange(OwnImpactMath.MachinePercent(row.ComputerCpuMs, row.ServerCpuCount, 3600)!.Value, 0.95, 0.97);
        Assert.Equal(OwnImpactMath.StateSlowed, Governor().Decide(Srv, row));
    }

    /// <summary>Section 8 slow-down proof: Normal, a 6% hour slows, a 4.5% hour keeps it slowed, a 3.9% hour releases it; one
    /// Warning on the way in, one Information on the way out, and both name the floor and the machine.</summary>
    [Fact]
    public void Normal_6_percent_slows_4_5_stays_3_9_releases_with_one_line_each_way()
    {
        var log = new Lines();
        var defs = Path.Combine(_dir, "defs.json");
        var urgent = U3EngineHarness.Standard("oig_urgent");
        urgent.CadenceTier = AlertCadence.Urgent;
        File.WriteAllText(defs, System.Text.Json.JsonSerializer.Serialize(new AlertDefinitionsFile
        {
            Alerts = new List<AlertDefinition> { U3EngineHarness.Standard("oig_safe"), urgent },
        }));
        var g = Governor(log: log, definitions: new AlertDefinitionService(NullLogger<AlertDefinitionService>.Instance, defs));

        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13.AddHours(-1), 2.0, 0.5)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13, 6.0, 2.0)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(1), 4.5, 2.0)));
        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13.AddHours(2), 3.9, 2.0)));

        var warning = Assert.Single(log.All, l => l.Level == LogLevel.Warning).Text;
        _out.WriteLine(warning);
        Assert.Contains("at least 6.0% of SQL Server's CPU and 2.00% of the machine", warning, StringComparison.Ordinal);
        Assert.Contains("in the hour to 14:00 UTC", warning, StringComparison.Ordinal);
        Assert.Contains("over the 5% ceiling", warning, StringComparison.Ordinal);
        Assert.Contains("1 of its 2 alert checks there and its deadlock read run every second time", warning, StringComparison.Ordinal);
        var info = Assert.Single(log.All, l => l.Level == LogLevel.Information).Text;
        Assert.Contains("at least 3.9%", info, StringComparison.Ordinal);
        Assert.Contains("run at their full rate again within one period.", info, StringComparison.Ordinal);   // FR-4, row S26
    }

    /// <summary>S15, S8b: a partial or not-measured hour changes nothing; decided while slowed it keeps the hour now running
    /// slowed (C2-03).</summary>
    [Fact]
    public void S15_a_partial_or_not_measured_hour_changes_nothing()
    {
        var g = Governor();
        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13, 50.0, 30.0, covered: 1800, partial: true)));   // S8b
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(1), 6.0, 2.0)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(2), 0.1, 0.01, covered: 1800, partial: true)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(3), 1, null, status: "not measured: SQL error 297")));
        Assert.True(g.WasSlowedAt(Srv, H13.AddHours(4).AddMinutes(30)), "a not-measured hour decided while slowed keeps the running hour slowed");
        Assert.False(g.WasSlowedAt(Srv, H13.AddMinutes(30)), "the partial hour was not over");
    }

    /// <summary>FR-3, row S15b: a slowed server stays slowed through 1 and 2 not-measured hours (S15) and is released at the 3rd,
    /// with ONE Information line naming the last reason; the running hour after the release is not slowed.</summary>
    [Fact]
    public void S15b_three_not_measured_hours_in_a_row_release_a_slowed_server_with_one_line_naming_the_reason()
    {
        var log = new Lines();
        var g = Governor(log: log);
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13, 6.0, 2.0)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(1), 1, null, status: "not measured: SQL error 297")));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(2), 1, null, status: "not measured: SQL error 297")));
        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13.AddHours(3), 1, null, status: "not measured: no window in the hour")));
        Assert.False(g.IsSlowed(Srv));
        Assert.False(g.WasSlowedAt(Srv, H13.AddHours(4).AddMinutes(30)), "the hour after the release is not slowed");
        var info = Assert.Single(log.All, l => l.Level == LogLevel.Information).Text;
        _out.WriteLine(info);
        Assert.Contains("not measured for 3 hours: no window in the hour", info, StringComparison.Ordinal);
        Assert.Contains("within one period", info, StringComparison.Ordinal);
    }

    /// <summary>FR-3, row S15b: the count is of not-measured hours IN A ROW; a measured hour (here a partial one, which judges
    /// nothing) starts it again, so 2 + 1 not-measured hours keep the server slowed.</summary>
    [Fact]
    public void S15b_a_measured_hour_between_not_measured_hours_starts_the_count_again()
    {
        var g = Governor();
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13, 6.0, 2.0)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(1), 1, null, status: "not measured: SQL error 297")));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(2), 1, null, status: "not measured: SQL error 297")));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(3), 0.1, 0.01, covered: 1800, partial: true)));
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13.AddHours(4), 1, null, status: "not measured: SQL error 297")));
        Assert.True(g.IsSlowed(Srv));
    }

    // ── C2-03: slowed hours h and h+1 ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>C2-03: a decision that leaves the server slowed adds the decided hour AND the hour now running; a release adds
    /// nothing; warn-only adds nothing.</summary>
    [Fact]
    public void C2_03_a_slowed_decision_adds_the_hour_and_the_running_hour()
    {
        var g = Governor();
        g.Decide(Srv, Hour(H13, 6.0, 2.0));
        Assert.True(g.WasSlowedAt(Srv, H13.AddMinutes(45)));
        Assert.True(g.WasSlowedAt(Srv, H13.AddHours(1).AddMinutes(30)));
        Assert.False(g.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(10)));
        g.Decide(Srv, Hour(H13.AddHours(1), 3.0, 2.0));   // released at the close of hour 14
        Assert.False(g.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(10)));
        Assert.True(g.WasSlowedAt(Srv, H13.AddHours(1).AddMinutes(30)), "a release removes no hour already slowed");
        Assert.False(g.WasSlowedAt("OTHER", H13.AddMinutes(45)));
    }

    /// <summary>C1-05: slowed hours are kept 49 hours deep.</summary>
    [Fact]
    public void C1_05_slowed_hours_are_kept_49_hours_deep()
    {
        var g = Governor();
        g.MarkSlowedForTests(Srv, H13);
        g.MarkSlowedForTests(Srv, H13.AddHours(49));
        Assert.True(g.WasSlowedAt(Srv, H13));
        g.MarkSlowedForTests(Srv, H13.AddHours(50));
        Assert.False(g.WasSlowedAt(Srv, H13));
    }

    /// <summary>Simulates a pair's due cycles through <see cref="OwnImpactGovernor.ShouldSkipPair"/>: a run stamps the answer,
    /// a skip stamps the skip clock, as AlertEvaluationService.DecideOwnImpactSkip and the standard path do.</summary>
    private static string Cycles(OwnImpactGovernor g, AlertDefinition alert, DateTime? firstAnswer, IEnumerable<DateTime> due)
    {
        DateTime? answer = firstAnswer, skipped = null;
        var outcome = new List<string>();
        foreach (var t in due)
        {
            if (g.ShouldSkipPair(alert, Srv, answer, skipped)) { skipped = t; outcome.Add("skip"); }
            else { answer = t; outcome.Add("run"); }
        }
        return string.Join(",", outcome);
    }

    /// <summary>S26b (C2-03): a 900 s alert on a server whose hour 13 was flagged at 14:00:10: the 13:45 answer is skipped at
    /// 14:00, then run, skip, run, skip inside the slowed hour 14, and 15:00 is skipped whichever side of the 15:00 write.</summary>
    [Fact]
    public void S26b_a_900_s_alert_runs_every_second_due_cycle_inside_one_slowed_hour()
    {
        var g = Governor();
        g.Decide(Srv, Hour(H13, 6.0, 2.0));
        var due = Enumerable.Range(0, 5).Select(i => H13.AddHours(1).AddMinutes(15 * i).AddSeconds(20)).ToList();
        Assert.Equal("skip,run,skip,run,skip", Cycles(g, U3EngineHarness.Standard("s26b"), H13.AddMinutes(45), due));
    }

    /// <summary>S26: a 21600 s hygiene alert answered in an over-ceiling hour is skipped once at its next due cycle (+6 h, the
    /// server long released) and runs at the one after.</summary>
    [Fact]
    public void S26_a_six_hourly_alert_answered_in_a_slowed_hour_is_skipped_once_six_hours_later()
    {
        var g = Governor();
        g.Decide(Srv, Hour(H13, 6.0, 2.0));
        g.Decide(Srv, Hour(H13.AddHours(1), 3.0, 2.0));   // released at the close of hour 14
        var due = new[] { H13.AddHours(6).AddMinutes(20), H13.AddHours(12).AddMinutes(20), H13.AddHours(18).AddMinutes(20) };
        Assert.Equal("skip,run,run", Cycles(g, U3EngineHarness.Standard("s26"), H13.AddMinutes(20), due));
    }

    /// <summary>S27: an alert whose period is the base tick (30 s) alternates the same way; a pair that never answered is never
    /// skipped.</summary>
    [Fact]
    public void S27_a_period_at_the_base_tick_alternates_and_a_pair_never_answered_is_never_skipped()
    {
        var g = Governor();
        g.Decide(Srv, Hour(H13, 6.0, 2.0));
        var due = Enumerable.Range(1, 6).Select(i => H13.AddHours(1).AddSeconds(30 * i)).ToList();
        Assert.Equal("run,skip,run,skip,run,skip", Cycles(g, U3EngineHarness.Standard("s27"), null, due));
    }

    // ── S20: what is never slowed (4.3, C1-12, C1-13) ─────────────────────────────────────────────────────────────────────

    /// <summary>S20, S19: urgent, routed, reachability, held, cumulative, event-count escalation and time-text alerts are never
    /// slowable; a plain standard alert is.</summary>
    [Theory]
    [InlineData("plain", true)]
    [InlineData("urgent", false)]
    [InlineData("routed", false)]
    [InlineData("reachability", false)]
    [InlineData("held", false)]
    [InlineData("cumulative", false)]
    [InlineData("escalation-window", false)]
    [InlineData("escalation-count-only", true)]
    [InlineData("DATEADD", false)]
    [InlineData("datediff", false)]
    [InlineData("GETDATE", false)]
    [InlineData("GetUtcDate", false)]
    [InlineData("SYSDATETIME", false)]
    [InlineData("SYSUTCDATETIME", false)]
    [InlineData("CURRENT_TIMESTAMP", false)]
    public void S20_what_is_never_slowed(string shape, bool slowable)
    {
        var a = U3EngineHarness.Standard("s20_" + shape.ToLowerInvariant());
        switch (shape)
        {
            case "urgent": a.CadenceTier = AlertCadence.Urgent; break;
            case "routed": a.QueryMode = "error_log_scan"; break;
            case "reachability": a.QueryMode = "connectivity_check"; break;
            case "held": a.HoldSeconds = 120; break;
            case "cumulative": a.ValueKind = AlertDefinition.CumulativeCounterKind; break;
            case "escalation-window": a.EscalationThresholdEvents = 3; a.EscalationWindowMinutes = 10; break;
            case "escalation-count-only": a.EscalationThresholdEvents = 3; break;
            case "plain": break;
            default: a.Query = "SELECT COUNT(*) AS value FROM sys.objects WHERE create_date > " + shape + "(hour, -1, 0)"; break;
        }
        Assert.Equal(slowable, OwnImpactGovernor.IsSlowable(a));

        var g = Governor();
        g.MarkSlowedForTests(Srv, H13);
        Assert.Equal(slowable, g.ShouldSkipPair(a, Srv, H13.AddMinutes(10), null));
    }

    /// <summary>C1-13: every id of AlertCadence.EventWindowAlerts is never slowable, read from the table (never a typed list),
    /// even with a plain query and no other reason.</summary>
    [Fact]
    public void C1_13_every_event_window_alert_is_never_slowable()
    {
        Assert.NotEmpty(AlertCadence.EventWindowAlerts);
        foreach (var id in AlertCadence.EventWindowAlerts.Keys)
            Assert.False(OwnImpactGovernor.IsSlowable(U3EngineHarness.Standard(id)), id);
    }

    // ── C1-08: the effect on the shipped catalogue ──────────────────────────────────────────────────────────────────────

    /// <summary>C1-08: from the shipped catalogue, the evaluations an hour per server with the server Normal and Slowed (each
    /// slowable alert every second due cycle), and N of M. Slowed is lower; every slowable alert is a standard one.</summary>
    [Fact]
    public void C1_08_the_safe_set_on_the_shipped_catalogue_lowers_the_evaluations_an_hour()
    {
        var json = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "alert-definitions.json"));
        var file = System.Text.Json.JsonSerializer.Deserialize<AlertDefinitionsFile>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var enabled = file.Alerts.Where(a => a.Enabled).ToList();
        var slowable = enabled.Where(OwnImpactGovernor.IsSlowable).ToList();
        double PerHour(AlertDefinition a) => 3600.0 / Math.Max(AlertEvaluationService.EffectiveFrequencySeconds(a), AlertEvaluationService.DefaultBaseTickSeconds);
        var normal = enabled.Sum(PerHour);
        var slowed = normal - slowable.Sum(PerHour) / 2.0;
        _out.WriteLine($"catalogue: {file.Alerts.Count} alerts, {enabled.Count} enabled, {slowable.Count} slowable");
        _out.WriteLine($"evaluations an hour per server: normal {normal:0.0}, slowed {slowed:0.0} (slowable {slowable.Sum(PerHour):0.0})");
        _out.WriteLine("slowable: " + string.Join(", ", slowable.Select(a => a.Id)));
        Assert.NotEmpty(slowable);
        Assert.True(slowed < normal);
        Assert.All(slowable, a => Assert.False(AlertEvaluationService.IsRoutedToBuiltInHandler(a)));
    }

    // ── S18, S18b: the keys ────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, 5)]
    [InlineData("abc", 5)]
    [InlineData("0", 5)]
    [InlineData("80", 5)]
    [InlineData("51", 5)]
    [InlineData("1", 1)]
    [InlineData("7", 7)]
    [InlineData("50", 50)]
    public void S18_OwnImpact_CeilingPercent_reads_1_to_50_else_5(string? value, int expected) =>
        Assert.Equal(expected, Governor(value is null ? Config() : Config(("OwnImpact:CeilingPercent", value))).CeilingPercent);

    [Theory]
    [InlineData(null, 1)]
    [InlineData("abc", 1)]
    [InlineData("-1", 1)]
    [InlineData("101", 1)]
    [InlineData("0", 0)]
    [InlineData("3", 3)]
    [InlineData("100", 100)]
    public void SB11_OwnImpact_MinMachinePercent_reads_0_to_100_else_1(string? value, int expected) =>
        Assert.Equal(expected, Governor(value is null ? Config() : Config(("OwnImpact:MinMachinePercent", value))).MinMachinePercent);

    /// <summary>S18b: SlowAtCeiling 0 warns only (flagged, nothing slowed, no hour added); "abc", 2 and absent slow.</summary>
    [Theory]
    [InlineData("0", "flagged")]
    [InlineData("abc", "slowed")]
    [InlineData("2", "slowed")]
    [InlineData(null, "slowed")]
    public void S18b_OwnImpact_SlowAtCeiling_0_warns_only(string? value, string expected)
    {
        var log = new Lines();
        var g = Governor(value is null ? Config() : Config(("OwnImpact:SlowAtCeiling", value)), log);
        Assert.Equal(expected, g.Decide(Srv, Hour(H13, 6.0, 2.0)));
        Assert.Equal(expected == "slowed", g.WasSlowedAt(Srv, H13.AddMinutes(30)));
        Assert.Equal(expected == "slowed", g.ShouldSkipPair(U3EngineHarness.Standard("s18b"), Srv, H13.AddMinutes(30), null));
        var warning = Assert.Single(log.All, l => l.Level == LogLevel.Warning).Text;
        if (expected == "flagged") Assert.Contains("warns only and slows nothing", warning, StringComparison.Ordinal);
        Assert.Equal(expected, g.Decide(Srv, Hour(H13.AddHours(1), 6.0, 2.0)));
        Assert.Single(log.All, l => l.Level == LogLevel.Warning);   // still over: no second warning
    }

    // ── S16: a restart restores the state from the store (C2-04) ─────────────────────────────────────────────────────────

    [Fact]
    public void S16_a_restart_while_slowed_restores_the_state_and_the_slowed_hours_from_the_store()
    {
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, "gh.db"));
        _owned.Add(store);
        var first = Governor(store: store);
        first.UtcNowForTests = () => H13.AddHours(2).AddMinutes(5);
        foreach (var (h, share) in new[] { (H13, 6.0), (H13.AddHours(1), 4.5) })
        {
            var row = Hour(h, share, 2.0);
            Assert.True(store.WriteOwnImpactHour(row with { StateAfter = first.Decide(Srv, row) }));
        }

        var restarted = Governor(store: store);
        restarted.UtcNowForTests = () => H13.AddHours(2).AddMinutes(10);
        Assert.True(restarted.IsSlowed(Srv));
        Assert.True(restarted.WasSlowedAt(Srv, H13.AddMinutes(30)));
        Assert.True(restarted.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(10)), "the hour now running is slowed (h+1 of the newest slowed row)");
        Assert.Equal(OwnImpactMath.StateNormal, restarted.Decide(Srv, Hour(H13.AddHours(2), 3.0, 2.0)));
    }

    // ── RB1-3: S11c ────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>S11c (RB1-3, R12): a slowed server whose next measured hour has no CPU count while MinMachinePercent is over 0
    /// cannot be over, so it is released to normal.</summary>
    [Fact]
    public void S11c_a_slowed_server_whose_measured_hour_has_no_cpu_count_is_released()
    {
        var g = Governor();
        Assert.Equal(OwnImpactMath.StateSlowed, g.Decide(Srv, Hour(H13, 6.0, 2.0)));
        Assert.Equal(OwnImpactMath.StateNormal, g.Decide(Srv, Hour(H13.AddHours(1), 6.0, null)));
        Assert.False(g.IsSlowed(Srv));
        Assert.False(g.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(10)));
    }

    // ── RB1-4: the hourly re-read in a process that does not measure (S17c, S17d, S17e) ───────────────────────────────────

    private HistoricalPerformanceService Store(string name)
    {
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: Path.Combine(_dir, name));
        _owned.Add(store);
        return store;
    }

    /// <summary>The measuring peer decides <paramref name="row"/> and stores it with its state_after, as the collector does.</summary>
    private static void PeerWrites(HistoricalPerformanceService store, OwnImpactGovernor peer, string server, OwnImpactHourRow row)
    {
        row = row with { ServerName = server };
        Assert.True(store.WriteOwnImpactHour(row with { StateAfter = peer.Decide(server, row) }));
    }

    private static OwnImpactGovernor Peer(HistoricalPerformanceService store)
    {
        var peer = Governor(store: store);
        peer.MeasuresHere = true;
        return peer;
    }

    /// <summary>S17c: an engine process whose collector stands down loaded hour 13 (normal) at 14:05; the measuring peer stores
    /// hour 14 slowed at 15:00:10; at 15:01 (before the close plus 2 minutes) nothing is re-read, at 15:03 the governor re-reads
    /// and follows the stored state_after: slowed, the running hour 15 slowed, and a slowable pair answered in it skipped.</summary>
    [Fact]
    public void S17c_a_process_that_does_not_measure_follows_the_stored_state_after_the_close_plus_2_minutes()
    {
        var store = Store("s17c.db");
        var peer = Peer(store);
        PeerWrites(store, peer, Srv, Hour(H13, 2.0, 0.5));
        var engine = Governor(store: store);
        var clock = H13.AddHours(1).AddMinutes(5);
        engine.UtcNowForTests = () => clock;
        Assert.False(engine.IsSlowed(Srv));

        PeerWrites(store, peer, Srv, Hour(H13.AddHours(1), 6.0, 2.0));
        clock = H13.AddHours(2).AddMinutes(1);
        Assert.False(engine.IsSlowed(Srv));
        clock = H13.AddHours(2).AddMinutes(3);
        Assert.True(engine.IsSlowed(Srv));
        Assert.Equal(OwnImpactMath.StateSlowed, engine.StateOf(Srv));
        Assert.True(engine.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(30)), "the hour now running is slowed (h+1 of the stored slowed row)");
        Assert.True(engine.ShouldSkipPair(U3EngineHarness.Standard("s17c"), Srv, H13.AddHours(2).AddMinutes(2), null));

        PeerWrites(store, peer, Srv, Hour(H13.AddHours(2), 3.0, 2.0));   // the peer releases hour 15
        clock = H13.AddHours(3).AddMinutes(4);
        Assert.False(engine.IsSlowed(Srv));
    }

    /// <summary>S17d: a re-read that fails keeps each server's last state (slowed stays slowed, normal never flips to slowed),
    /// logs once at Debug per server and hour, and is tried again the next hour; no Warning.</summary>
    [Fact]
    public void S17d_a_failed_re_read_keeps_the_last_state_logs_once_at_debug_and_retries_next_hour()
    {
        var path = Path.Combine(_dir, "s17d.db");
        var store = Store("s17d.db");
        var peer = Peer(store);
        PeerWrites(store, peer, "A", Hour(H13, 6.0, 2.0));
        PeerWrites(store, peer, "B", Hour(H13, 2.0, 0.5));
        var log = new Lines();
        var engine = Governor(log: log, store: store);
        var clock = H13.AddHours(1).AddMinutes(5);
        engine.UtcNowForTests = () => clock;
        Assert.True(engine.IsSlowed("A"));
        Assert.False(engine.IsSlowed("B"));

        using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared"))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE own_impact_hourly;";
            cmd.ExecuteNonQuery();
        }

        int Debugs() => log.All.Count(l => l.Level == LogLevel.Debug && l.Text.Contains("could not be re-read", StringComparison.Ordinal));
        clock = H13.AddHours(2).AddMinutes(3);
        Assert.True(engine.IsSlowed("A"));
        Assert.False(engine.IsSlowed("B"));
        Assert.False(engine.WasSlowedAt("B", H13.AddHours(2).AddMinutes(30)));
        Assert.Equal(2, Debugs());
        clock = H13.AddHours(2).AddMinutes(40);
        Assert.True(engine.IsSlowed("A"));
        Assert.False(engine.IsSlowed("B"));
        Assert.Equal(2, Debugs());
        clock = H13.AddHours(3).AddMinutes(3);
        Assert.False(engine.IsSlowed("B"));
        Assert.Equal(3, Debugs());
        Assert.DoesNotContain(log.All, l => l.Level == LogLevel.Warning);
    }

    /// <summary>S17e: a process that measures (its collector's gate open) never re-reads: its own decision is the state, so a
    /// row a peer stores for the same server does not move it.</summary>
    [Fact]
    public void S17e_a_process_that_measures_never_re_reads()
    {
        var store = Store("s17e.db");
        var peer = Peer(store);
        PeerWrites(store, peer, Srv, Hour(H13, 2.0, 0.5));
        var measuring = Governor(store: store);
        measuring.MeasuresHere = true;
        var clock = H13.AddHours(1).AddMinutes(5);
        measuring.UtcNowForTests = () => clock;
        Assert.False(measuring.IsSlowed(Srv));

        PeerWrites(store, peer, Srv, Hour(H13.AddHours(1), 6.0, 2.0));
        clock = H13.AddHours(2).AddMinutes(3);
        Assert.False(measuring.IsSlowed(Srv));
        Assert.False(measuring.WasSlowedAt(Srv, H13.AddHours(2).AddMinutes(30)));
    }

    /// <summary>C2-04: a store read that fails starts the server at normal and logs ONE Warning.</summary>
    [Fact]
    public void S16_a_store_read_that_fails_starts_normal_with_one_warning()
    {
        var path = Path.Combine(_dir, "gh-broken.db");
        var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path);
        _owned.Add(store);
        using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared"))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE own_impact_hourly;";
            cmd.ExecuteNonQuery();
        }
        var log = new Lines();
        var g = Governor(log: log, store: store);
        Assert.False(g.IsSlowed(Srv));
        Assert.False(g.WasSlowedAt(Srv, H13));
        Assert.Single(log.All, l => l.Level == LogLevel.Warning && l.Text.Contains("could not be read", StringComparison.Ordinal));
    }
}
