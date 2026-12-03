/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane service-heavy-collectors-cadence-and-history-size, Part G: the Scheduler Health card "SQLTriage's own impact" (meta
/// RB1-1). The card's lines are built by <see cref="OwnImpactView"/> from stored rows; each test builds the rows here.
/// </summary>
public sealed class OwnImpactViewTests : IDisposable
{
    private const string Srv = "SRV01";
    private static readonly DateTime H13 = new(2026, 11, 24, 13, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = H13.AddHours(1).AddMinutes(20);
    private static readonly OwnImpactSettings Settings = new(5, 1, true, 37, 74, true);

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oiv-" + Guid.NewGuid().ToString("N"));

    public OwnImpactViewTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A measured hour: this computer 216 s of SQL Server's 3,480 s (6.2%) and 1.50% of a 4-core machine; the
    /// measuring process 200 s, all SQLTriage 230 s, the measurement 1.2 s; one statement in the plan cache.</summary>
    private static OwnImpactHourRow Slowed(DateTime hourUtc, string state = OwnImpactMath.StateSlowed, int covered = 3600, bool partial = false,
        int? cpus = 4, string? top3 = null) =>
        new(Srv, hourUtc, OwnImpactMath.Measured, "service 4242", 360, covered, partial, state,
            200000, 216000, 230000, 1200, 3480000, 3600000, 12345678, 900000, 4000, 2048, 5, 6,
            top3 ?? OwnImpactMath.Top3Json(new[] { new OwnImpactTopStatement("0x1A2B", "SELECT name FROM sys.databases", 45000, 1440, 99) }),
            cpus);

    private static IReadOnlyList<string> Lines(params OwnImpactHourRow[] rows) =>
        OwnImpactView.Lines(OwnImpactView.FromRows(Srv, rows), Settings, Now);

    /// <summary>C2-15 with SB-11/R13, R8 and RB1-1: a slowed server's card names both floors with "at least", the three figures,
    /// the reads, the connections and the measurement, the plan-cache label, who measured, and what slows in real numbers.</summary>
    [Fact]
    public void C2_15_a_slowed_servers_card_names_both_floors_and_what_slows()
    {
        var view = OwnImpactView.FromRows(Srv, new[] { Slowed(H13) });
        var lines = OwnImpactView.Lines(view, Settings, Now);
        foreach (var l in lines) _out.WriteLine(l);
        Assert.Equal(new[]
        {
            "SRV01: at least 6.2% of SQL Server's CPU and 1.50% of the machine in the hour to 14:00 UTC (216.0 s of 3,480 s; a floor, the true share can be higher); at least 6.2% over 1 of 24 hours.",
            "Of SQL Server's CPU, the measuring process used at least 5.7% and every SQLTriage install together at least 6.6%.",
            "Reads at least 12.3 M, up to 5 connections (1 is the measurement's). Of which the measurement: 1.2 s.",
            OwnImpactView.PlanCacheLabel,
            "SELECT name FROM sys.databases (CPU at least 45.0 s, 1,440 runs)",
            "Measured by the service.",
            "Over the 5% ceiling: 37 of 74 checks and the deadlock read at half rate.",
        }, lines);
        Assert.True(OwnImpactView.IsOver(view));
    }

    /// <summary>I1, C1-10: a store that could not be read (absent, or a read that fails) says so, and never shows 0%.</summary>
    [Fact]
    public void I1_a_store_that_could_not_be_read_says_so_and_never_shows_0_percent()
    {
        var path = Path.Combine(_dir, "gh.db");
        using var store = new HistoricalPerformanceService(NullLogger<HistoricalPerformanceService>.Instance, dbPath: path);
        using (var c = SqliteCipherHelper.OpenEncrypted($"Data Source={path};Mode=ReadWriteCreate;Cache=Shared"))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DROP TABLE own_impact_hourly;";
            cmd.ExecuteNonQuery();
        }
        foreach (var view in new[] { OwnImpactView.Read(store, Srv, Now), OwnImpactView.Read(null, Srv, Now) })
        {
            Assert.True(view.CouldNotRead);
            var line = Assert.Single(OwnImpactView.Lines(view, Settings, Now));
            _out.WriteLine(line);
            Assert.Contains("could not read", line, StringComparison.Ordinal);
            Assert.DoesNotContain("%", line, StringComparison.Ordinal);
            Assert.False(OwnImpactView.IsOver(view));
        }
    }

    /// <summary>SB-11 / R12 (SB11-g): with no CPU count the card says "machine size unknown"; it still reads "at least".</summary>
    [Fact]
    public void SB11_g_no_cpu_count_says_machine_size_unknown()
    {
        var first = Lines(Slowed(H13, OwnImpactMath.StateNormal, cpus: null))[0];
        Assert.StartsWith("SRV01: at least 6.2% of SQL Server's CPU (machine size unknown) in the hour to 14:00 UTC", first, StringComparison.Ordinal);
    }

    /// <summary>C2-15, C1-09: a part hour says how many minutes were measured.</summary>
    [Fact]
    public void A_part_hour_says_how_many_minutes_were_measured()
    {
        Assert.Contains("Part hour: 41 of 60 minutes measured.", Lines(Slowed(H13, OwnImpactMath.StateNormal, covered: 2460, partial: true)));
    }

    /// <summary>R8, S12: no SQLTriage statement in the plan cache (an empty list) says so, and that the cache may have dropped them.</summary>
    [Fact]
    public void S12_an_empty_top_three_says_the_plan_cache_holds_none()
    {
        var lines = Lines(Slowed(H13, OwnImpactMath.StateNormal, top3: "[]"));
        Assert.Contains(OwnImpactView.NoStatementsLine, lines);
        Assert.DoesNotContain(OwnImpactView.PlanCacheLabel, lines);
    }

    /// <summary>S18b: a flagged server (SlowAtCeiling 0) says "warning only"; a normal one has no ceiling line and is not red.</summary>
    [Fact]
    public void S18b_flagged_says_warning_only_and_normal_says_nothing_of_the_ceiling()
    {
        Assert.Equal("Over the 5% ceiling: warning only.", Lines(Slowed(H13, OwnImpactMath.StateFlagged))[^1]);
        var normal = OwnImpactView.FromRows(Srv, new[] { Slowed(H13, OwnImpactMath.StateNormal) });
        Assert.DoesNotContain(OwnImpactView.Lines(normal, Settings, Now), l => l.Contains("ceiling", StringComparison.Ordinal));
        Assert.False(OwnImpactView.IsOver(normal));
        Assert.False(OwnImpactView.Card(normal, Settings, Now).Over);
    }

    /// <summary>FR-6: a flagged server (SlowAtCeiling 0, warned and not slowed) is over the ceiling, so its card shows the red
    /// line exactly as a slowed one does.</summary>
    [Fact]
    public void FR6_a_flagged_servers_card_shows_the_red_line()
    {
        var flagged = OwnImpactView.FromRows(Srv, new[] { Slowed(H13, OwnImpactMath.StateFlagged) });
        Assert.True(OwnImpactView.IsOver(flagged));
        var card = OwnImpactView.Card(flagged, Settings, Now);
        Assert.True(card.Over);
        Assert.Equal("Over the 5% ceiling: warning only.", card.Lines[^1]);
        Assert.True(OwnImpactView.Card(OwnImpactView.FromRows(Srv, new[] { Slowed(H13) }), Settings, Now).Over);
    }

    /// <summary>FR-5, row S17m: the newest stored row's hour ended more than 2 hours ago (hour to 14:00 UTC, now 19:20): the line
    /// states its age, there is no present-tense "Over the" line and no red, and the state line says "was over"; at exactly 2
    /// hours (16:00) the row is still current and red.</summary>
    [Fact]
    public void S17m_a_newest_row_older_than_2_hours_states_its_age_and_is_never_red()
    {
        foreach (var state in new[] { OwnImpactMath.StateSlowed, OwnImpactMath.StateFlagged })
        {
            var view = OwnImpactView.FromRows(Srv, new[] { Slowed(H13, state) });
            var late = H13.AddHours(6).AddMinutes(20);
            var card = OwnImpactView.Card(view, Settings, late);
            foreach (var l in card.Lines) _out.WriteLine(l);
            Assert.StartsWith("SRV01: at least 6.2% of SQL Server's CPU and 1.50% of the machine in the hour to 14:00 UTC, 5 hours ago (216.0 s",
                card.Lines[0], StringComparison.Ordinal);
            Assert.Equal("Was over the 5% ceiling in that hour; no newer hour is stored.", card.Lines[^1]);
            Assert.DoesNotContain(card.Lines, l => l.StartsWith("Over the", StringComparison.Ordinal));
            Assert.False(card.Over, state);
            Assert.True(OwnImpactView.IsStale(view, late));

            var atTwoHours = OwnImpactView.Card(view, Settings, H13.AddHours(3));
            Assert.False(OwnImpactView.IsStale(view, H13.AddHours(3)));
            Assert.True(atTwoHours.Over, state);
            Assert.StartsWith("Over the 5% ceiling", atTwoHours.Lines[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("ago", atTwoHours.Lines[0], StringComparison.Ordinal);
        }

        var gap = new OwnImpactHourRow(Srv, H13, OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNeedsPermission), "desktop 77", 6, 3600, false,
            OwnImpactMath.StateNormal, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        Assert.Equal("SRV01: not measured: needs VIEW SERVER STATE in the hour to 14:00 UTC, 3 hours ago.",
            OwnImpactView.Lines(OwnImpactView.FromRows(Srv, new[] { gap }), Settings, H13.AddHours(4).AddMinutes(1))[0]);
    }

    /// <summary>S2: a not-measured hour names its reason, shows no share, and still says who measured.</summary>
    [Fact]
    public void S2_a_not_measured_hour_names_its_reason_and_no_share()
    {
        var row = new OwnImpactHourRow(Srv, H13, OwnImpactMath.NotMeasured(OwnImpactMath.ReasonNeedsPermission), "desktop 77", 6, 3600, false,
            OwnImpactMath.StateNormal, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        var lines = Lines(row);
        Assert.Equal(new[] { "SRV01: not measured: needs VIEW SERVER STATE in the hour to 14:00 UTC.", "Measured by the desktop app." }, lines);
    }

    /// <summary>C2-15 row S17d: Watch my servers off and no row: the card says why nothing is measured; with the switch on and
    /// no row yet it says when the next hour closes.</summary>
    [Fact]
    public void S17d_watch_my_servers_off_and_no_row_says_not_measured()
    {
        var empty = OwnImpactView.FromRows(Srv, Array.Empty<OwnImpactHourRow>());
        Assert.Equal("SRV01: not measured: " + AlertEngineGate.SwitchLabel + " is off.",
            Assert.Single(OwnImpactView.Lines(empty, Settings with { SwitchOn = false }, Now)));
        Assert.Equal("SRV01: no finished hour is stored for the last 24 hours yet; the next hour closes at 15:00 UTC.",
            Assert.Single(OwnImpactView.Lines(empty, Settings, Now)));
    }

    /// <summary>"over N of 24 hours": this computer's CPU over SQL Server's, summed over the measured hours only.</summary>
    [Fact]
    public void The_day_figure_sums_the_measured_hours_only()
    {
        var gap = new OwnImpactHourRow(Srv, H13.AddHours(-1), OwnImpactMath.NotMeasured("SQL error 297"), "service 1", 0, 0, true,
            OwnImpactMath.StateNormal, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        var view = OwnImpactView.FromRows(Srv, new[] { Slowed(H13.AddHours(-2), OwnImpactMath.StateNormal), gap, Slowed(H13) });
        Assert.Equal(2, view.DayHours);
        Assert.Equal(100.0 * 432000 / 6960000, view.DaySharePercent!.Value, 6);
        Assert.Equal(H13, view.Newest!.HourUtc);
    }
}
