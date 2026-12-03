/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using Xunit;
using DiskIoPage = SQLTriage.Pages.DiskIo;

namespace SQLTriage.Tests;

/// <summary>
/// K7c (W3-02), lane antigravity-waves-1-7-land, stage A2, group p1. INVARIANT: on /disk-io a file latency that no
/// alert judged is never drawn in a judged colour, and the page says why in the words the Live Timeline tiles use.
///
/// <para>Shape rows (rule state x latency -> heat variable, note):
/// both alerts on, below the thresholds -> green (--hot-mid), no note |
/// both alerts on, over a threshold -> amber or red, no note |
/// both alerts off, any latency -> not judged (--hot-cold), "X is off: its measure is not coloured." for each |
/// one alert off, latency on ITS measure -> not judged, its note |
/// one alert off, latency only on the OTHER measure -> judged by the alert that is on |
/// one alert off, the other over its threshold -> amber or red (a judged breach still shows) |
/// an alert missing or the store damaged (thresholds not loaded) -> not judged, "Alert thresholds not loaded: nothing is coloured.".</para>
///
/// <para>RED on the stage base 4159bd87: an off or missing alert gave --hot-mid (green) for any latency, and the page
/// had no note (HeatNotes is absent, so it is reached by reflection and this file compiles on the base).</para>
/// </summary>
public sealed class DiskIoNotJudgedHeatTests
{
    private const string NotJudged = "--hot-cold";

    private static LiveTileRules Rules(bool readOn = true, bool writeOn = true) => new(
        Loaded: true,
        LearnedLimits: false,
        LatencyRead: new LiveTileAlert("disk_latency_read", "Disk Read Latency", readOn, 20, 50, "greater_than"),
        LatencyWrite: new LiveTileAlert("disk_latency_write", "Disk Write Latency", writeOn, 20, 50, "greater_than"),
        SpaceLow: null,
        AgSyncBehind: null,
        AgRedoQueue: null);

    private static IReadOnlyList<string> HeatNotes(LiveTileRules rules)
    {
        var method = typeof(DiskIoPage).GetMethod("HeatNotes", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.True(method != null,
            "Pages/DiskIo.razor has no HeatNotes(LiveTileRules): the page cannot say why a file is not coloured (K7c, W3-02)");
        return (IReadOnlyList<string>)method!.Invoke(null, new object[] { rules })!;
    }

    [Fact]
    public void A_latency_judged_by_alerts_that_are_on_keeps_its_colour()
    {
        var rules = Rules();

        Assert.Equal("--hot-cold", DiskIoPage.HeatVarForFile(null, null, rules));
        Assert.Equal("--hot-mid", DiskIoPage.HeatVarForFile(12.0, 12.0, rules));
        Assert.Equal("--hot-warm", DiskIoPage.HeatVarForFile(25.0, 5.0, rules));
        Assert.Equal("--hot-hot", DiskIoPage.HeatVarForFile(5.0, 55.0, rules));
    }

    [Theory]
    [InlineData(false, false, 100.0, 100.0)]   // both off: nothing judged it
    [InlineData(false, true, 100.0, 5.0)]      // the read alert is off and the file has read latency
    [InlineData(true, false, 5.0, 100.0)]      // the write alert is off and the file has write latency
    [InlineData(false, false, 0.5, null)]      // any latency at all on an unjudged measure
    public void A_latency_on_a_measure_whose_alert_is_off_is_never_green(bool readOn, bool writeOn, double? readMs, double? writeMs)
    {
        Assert.Equal(NotJudged, DiskIoPage.HeatVarForFile(readMs, writeMs, Rules(readOn, writeOn)));
    }

    [Fact]
    public void An_alert_that_is_off_does_not_hide_the_other_alerts_verdict()
    {
        // Read alert off, no read latency: the write alert alone judges the file.
        Assert.Equal("--hot-mid", DiskIoPage.HeatVarForFile(null, 5.0, Rules(readOn: false)));
        // Read alert off WITH read latency, and the write alert breached: the breach still shows.
        Assert.Equal("--hot-hot", DiskIoPage.HeatVarForFile(100.0, 55.0, Rules(readOn: false)));
        Assert.Equal("--hot-warm", DiskIoPage.HeatVarForFile(25.0, 100.0, Rules(writeOn: false)));
    }

    [Fact]
    public void When_the_thresholds_did_not_load_nothing_is_coloured()
    {
        // The alert store is damaged: LiveTileRules.None (row T3 of the tiles).
        Assert.Equal(NotJudged, DiskIoPage.HeatVarForFile(100.0, 100.0, LiveTileRules.None));

        // One latency alert is missing from the catalogue: the note says "nothing is coloured", so nothing is.
        var readMissing = Rules() with { Loaded = false, LatencyRead = null };
        Assert.Equal(NotJudged, DiskIoPage.HeatVarForFile(5.0, 55.0, readMissing));
        Assert.Equal(NotJudged, DiskIoPage.HeatVarForFile(100.0, 5.0, readMissing));
    }

    [Fact]
    public void The_page_says_why_in_the_tiles_own_words()
    {
        Assert.Empty(HeatNotes(Rules()));

        Assert.Equal(new[] { "Disk Read Latency is off: its measure is not coloured." }, HeatNotes(Rules(readOn: false)).ToArray());
        Assert.Equal(
            new[] { "Disk Read Latency is off: its measure is not coloured.", "Disk Write Latency is off: its measure is not coloured." },
            HeatNotes(Rules(readOn: false, writeOn: false)).ToArray());

        Assert.Equal(new[] { LiveTileLayout.ThresholdsNotLoaded }, HeatNotes(LiveTileRules.None).ToArray());
    }

    /// <summary>The same rules give the Live Timeline strip and /disk-io the same sentences: every note this page
    /// shows is one the tiles show too (the tiles also speak for the space and AG alerts, which this page does not use).</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Every_note_is_one_the_live_timeline_tiles_show_for_the_same_rules(bool readOn, bool writeOn)
    {
        var rules = Rules(readOn, writeOn);
        var tiles = LiveTileLayout.Build(Array.Empty<LiveSample>(), null, rules).Notes;

        var page = HeatNotes(rules);
        Assert.NotEmpty(page);
        Assert.All(page, note => Assert.Contains(note, tiles));

        var damaged = HeatNotes(LiveTileRules.None);
        var tilesDamaged = LiveTileLayout.Build(Array.Empty<LiveSample>(), null, LiveTileRules.None).Notes;
        Assert.All(damaged, note => Assert.Contains(note, tilesDamaged));
    }
}
