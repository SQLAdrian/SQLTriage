/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// Lane live-timeline-chips-4b (meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4b-live-timeline-chips.md, 4.2 to 4.4):
/// the samples the chip strip's tests share. Every sample is the REAL NEW2022 capture 1 (2026-11-28, capture-4b-rest: three idle
/// holders, a backup, its chk reading) or the REAL `.` capture's AG rows (LiveTileSamples.Ag), with the values a row needs edited
/// to a value the producer sends; each test says which. The hand-made shapes (a low-memory signal, a Linux server, an MI error)
/// are LABELLED hand-made: no instance here can be forced into them.
/// </summary>
internal static class LiveChipSamples
{
    internal const string Server = "MSI\\NEW2022";

    internal static (LiveSample Sample, IReadOnlyDictionary<string, int> Ids) Captured(string server = "new2022", int n = 1)
    {
        var c = LiveSampleFixtures.Load(server, n);
        return (LiveSampleMath.Compose(Server, LiveSampleFixtures.Batch(LiveSampleFixtures.Copy(c)), null, 2, DateTime.UtcNow), c.Ids);
    }

    internal static LiveSample Edit(LiveSample s, int sessionId, Func<LiveSessionRow, LiveSessionRow> edit) =>
        s with { Rows = s.Rows.Select(r => r.Session.SessionId == sessionId ? edit(r) : r).ToArray() };

    /// <summary>The rows of <paramref name="s"/> without <paramref name="sessionId"/>'s row (its request had not started, or had ended).</summary>
    internal static LiveSample Without(LiveSample s, int sessionId) => s with { Rows = s.Rows.Where(r => r.Session.SessionId != sessionId).ToArray() };

    /// <summary>SG3: <paramref name="s"/> as the ring held it <paramref name="secondsBefore"/> earlier (both clocks moved; the rows are the capture's own).</summary>
    internal static LiveSample Earlier(LiveSample s, int secondsBefore) =>
        s with { ServerUtc = s.ServerUtc!.Value.AddSeconds(-secondsBefore), ServerLocal = s.ServerLocal!.Value.AddSeconds(-secondsBefore) };

    /// <summary>
    /// Small-gate correction SG3 (the MAINT run is read from the ring): the ring after the page watched <paramref name="shown"/>
    /// for <paramref name="seconds"/>, one sample every tick (the capture's own 2 s), oldest first, ending with
    /// <paramref name="shown"/> itself. Each earlier sample is <see cref="Earlier"/>; <paramref name="edit"/> (seconds before,
    /// sample) may change it to a shape the producer sends, or return null for a missed tick (the ring keeps no failed sample,
    /// SG10). With no edit the run reaches the ring's oldest sample, so a MAINT chip's age is "at least" (row M10c).
    /// </summary>
    internal static LiveSample[] Watched(LiveSample shown, int seconds, Func<int, LiveSample, LiveSample?>? edit = null)
    {
        int tick = shown.TickSeconds > 0 ? shown.TickSeconds : throw new InvalidOperationException("the sample has no tick");
        var ring = new List<LiveSample>();
        for (int t = seconds; t > 0; t -= tick)
        {
            var e = Earlier(shown, t);
            if ((edit == null ? e : edit(t, e)) is { } kept) ring.Add(kept);
        }
        ring.Add(shown);
        return ring.ToArray();
    }

    internal static LiveTileAlert Alert(string id, string name, double? warning, double? critical, bool enabled = true) =>
        new(id, name, enabled, warning, critical, "greater_than");

    /// <summary>The shipped thresholds and names of the three chip alerts (Config/alert-definitions.json at 6bb39bc0).</summary>
    internal static LiveChipRules Shipped() => new(true, false,
        Alert("cpu_os_usage", "OS CPU Usage", 90, 95), Alert("tempdb_space_used", "TempDB Space Used", 80, 90), Alert("os_paging", "Memory Pressure Signal", 0, 1));

    /// <summary>
    /// The `.` capture's AG rows plus ONE remote replica of AgTestAGD whose send-plus-redo is <paramref name="mb"/> MB, every
    /// captured replica's two queue figures set to "not reported", so only the remote replica can colour (A11).
    /// EDITED, and why: no committed `.` capture holds a row that may colour. Both the 4a capture (6bb39bc0 tick-dot-1.json)
    /// and this lane's re-capture hold, for AgTestAGD, only the LOCAL primary row (MSI, is_local 1), and for AgTestDAG a local
    /// SECONDARY (so only its local row is drawn, A5) and a far row with is_local null. The remote row is the producer's own
    /// AgTestAGD/MSI row with replica OTHER, is_local 0, role SECONDARY: the shape LiveTileMathTests'
    /// A11_a_remote_replica_seen_from_the_primary_may_be_coloured builds, and the flags are derived by LiveTileMath.Replicas
    /// (the product's rule), never set by hand.
    /// </summary>
    internal static SQLTriage.Data.Models.LiveTiles AgBehind(long mb)
    {
        var t = LiveTileSamples.Ag();
        var rows = t.Replicas.SelectMany(r => r.AgName == "AgTestAGD" && r.IsLocal == true
            ? new[] { r, r with { ReplicaName = "OTHER", IsLocal = false, Role = "SECONDARY" } }   // edited: a remote replica seen from the primary
            : new[] { r });
        var flagged = LiveTileMath.Replicas(rows.ToArray());
        var target = flagged.Single(r => r.Drawn && r.MayColour);
        return t with { Replicas = flagged.Select(r => ReferenceEquals(r, target) ? r with { MaxDbSendRedoKb = mb * 1024, MaxDbRedoKb = 0 } : r with { MaxDbSendRedoKb = null, MaxDbRedoKb = null }).ToArray() };
    }

    /// <summary>
    /// Row A2b (rest-gate ruling SG13): <see cref="AgBehind"/>'s shape with TWO remote replicas of AgTestAGD, OTHER then THIRD
    /// in the rows' order, whose send-plus-redo is <paramref name="otherMb"/> and <paramref name="thirdMb"/> MB; every other
    /// replica's two queue figures "not reported". EDITED as AgBehind is (each remote row is the producer's own AgTestAGD/MSI
    /// row with another replica name, is_local 0, role SECONDARY), and the flags are derived by LiveTileMath.Replicas (the
    /// product's rule), never set by hand.
    /// </summary>
    internal static SQLTriage.Data.Models.LiveTiles AgTwoBehind(long otherMb, long thirdMb)
    {
        var t = LiveTileSamples.Ag();
        var rows = t.Replicas.SelectMany(r => r.AgName == "AgTestAGD" && r.IsLocal == true
            ? new[] { r, r with { ReplicaName = "OTHER", IsLocal = false, Role = "SECONDARY" }, r with { ReplicaName = "THIRD", IsLocal = false, Role = "SECONDARY" } }   // edited: two remote replicas seen from the primary
            : new[] { r });
        var flagged = LiveTileMath.Replicas(rows.ToArray());
        var mb = new Dictionary<string, long>(StringComparer.Ordinal) { ["OTHER"] = otherMb, ["THIRD"] = thirdMb };
        var targets = flagged.Where(r => r.Drawn && r.MayColour).Select(r => r.ReplicaName).ToArray();
        if (!targets.SequenceEqual(new[] { "OTHER", "THIRD" })) throw new InvalidOperationException("the two remote replicas alone may colour: " + string.Join(", ", targets));
        return t with { Replicas = flagged.Select(r => r.Drawn && r.MayColour ? r with { MaxDbSendRedoKb = mb[r.ReplicaName] * 1024, MaxDbRedoKb = 0 } : r with { MaxDbSendRedoKb = null, MaxDbRedoKb = null }).ToArray() };
    }

    /// <summary>
    /// Every kind at once, for the de-DE case and the text tests: idle1 idle 3.5 h (12,600 s, FormatAge's fraction branch, C3-H4),
    /// the burner waiting 12,345 ms on RESOURCE_SEMAPHORE, both memory signals on (HAND-MADE), tempdb 86.4%, the CPU ring record
    /// 96% with SQL Server 30%, an AG replica 1,234 MB behind (a group comma), the backup's real row, watched for 12 s in the ring
    /// (SG3: the MAINT run covers 12 s from the ring's oldest sample).
    /// </summary>
    internal static (LiveSample Shown, LiveSample[] Ring, LiveChipRules Rules, LiveTileRules TileRules) Busy()
    {
        var (s0, ids) = Captured();
        var now = s0.ServerLocal!.Value;
        var s = Edit(s0, ids["idle1"], r => r with { LastRequestEndTime = now.AddSeconds(-12_600), TranBeginTime = now.AddSeconds(-13_000) });
        s = Edit(s, ids["burner"], r => r with { WaitType = "RESOURCE_SEMAPHORE", WaitTimeMs = 12_345 });
        var rec = new LiveMachineCpu(s.ServerUtc!.Value.AddSeconds(-30), 30, 4);
        s = s with
        {
            Chk = new LiveChkReading(LiveReadStatus.Read, null, true, true, LiveReadStatus.Read, null, 86.4),
            Tiles = AgBehind(1234),
            MachineCpu = new[] { rec },
        };
        return (s, Watched(s, 12), Shipped(), LiveTileSamples.Defaults());
    }
}

/// <summary>
/// <see cref="LiveChipLayout"/>: the words, the muted line and the censuses of the chip set (6(b), 6(c)) and the tempdb tripwire
/// (C2-H1). Proof rows PR-M5n, PR-N2a, PR-T1, PR-G4, PR-A2, PR-A2w, PR-A3, PR-S3 are pinned here (meta builder-rest mutations.json).
/// </summary>
public sealed class LiveChipLayoutTests
{
    private static LiveChipStrip Build(LiveSample? shown, IReadOnlyList<LiveSample> ring, DateTime? at, LiveChipRules rules, LiveTileRules? tiles = null) =>
        LiveChipLayout.Build(shown, ring, at, rules, tiles ?? LiveTileSamples.Defaults());

    private static LiveChipStrip Build(LiveSample s, LiveChipRules rules) => Build(s, new[] { s }, s.ServerUtc, rules);

    /// <summary>SG3: <paramref name="s"/> drawn after the page watched it for 12 s (a MAINT run needs 10 s in the ring).</summary>
    private static LiveChipStrip Watched(LiveSample s, LiveChipRules rules) => Build(s, LiveChipSamples.Watched(s, 12), s.ServerUtc, rules);

    private static LiveChipView Chip(LiveChipStrip strip, LiveChipKind kind) => Assert.Single(strip.Chips, c => c.Kind == kind);

    // ── the words (section 1, C1-M6, C2-M2, C3-M5) ──

    [Fact]
    public void Every_chip_says_what_is_wrong_in_plain_words()
    {
        var (s, ring, rules, tiles) = LiveChipSamples.Busy();
        var strip = Build(s, ring, s.ServerUtc, rules, tiles);
        Assert.Equal("Server CPU 96%: SQL Server 30%, everything else 66%", Chip(strip, LiveChipKind.Cpu).Text);
        Assert.Equal("tempdb is 86.4% full", Chip(strip, LiveChipKind.Tempdb).Text);
        Assert.Equal("1 query waiting for a memory grant, longest 12 s", Chip(strip, LiveChipKind.MemGrant).Text);
        Assert.Equal("Memory pressure: Windows reports low physical memory; SQL Server reports low physical memory", Chip(strip, LiveChipKind.MemPressure).Text);
        Assert.StartsWith("AG behind: ", Chip(strip, LiveChipKind.Ag).Text, StringComparison.Ordinal);
        Assert.EndsWith(", 1,234 MB to send and redo", Chip(strip, LiveChipKind.Ag).Text, StringComparison.Ordinal);
        var idle = Chip(strip, LiveChipKind.Idle);
        Assert.StartsWith("3 sessions idle with a transaction open; longest idle SPID ", idle.Text, StringComparison.Ordinal);
        Assert.Contains(" idle 3.5 h, transaction open 3.6 h", idle.Text, StringComparison.Ordinal);
        Assert.True(idle.Clickable);
        Assert.StartsWith("Backup running: ", Chip(strip, LiveChipKind.Maint).Text, StringComparison.Ordinal);
        Assert.True(Chip(strip, LiveChipKind.Maint).Clickable);
        Assert.False(Chip(strip, LiveChipKind.Cpu).Clickable);
        // 4.4: AG, SPACE, MEM (grant first), CPU, IDLE, MAINT.
        Assert.Equal(new[] { LiveChipKind.Ag, LiveChipKind.Tempdb, LiveChipKind.MemGrant, LiveChipKind.MemPressure, LiveChipKind.Cpu, LiveChipKind.Idle, LiveChipKind.Maint },
            strip.Chips.Select(c => c.Kind).ToArray());
        Assert.Empty(strip.Notes);
        // The class carries the level: both signals on is red at os_paging's shipped critical 1 (G4b).
        Assert.Equal("live-chip live-chip-critical", Chip(strip, LiveChipKind.MemPressure).Class);
        Assert.Equal("live-chip live-chip-warning", Chip(strip, LiveChipKind.Tempdb).Class);
    }

    [Fact]
    public void One_idle_holder_says_its_session_its_ages_and_I4_a_missing_transaction_age()
    {
        var (s0, ids) = LiveChipSamples.Captured();
        var only = s0 with { Rows = s0.Rows.Where(r => r.Session.SessionId != ids["idle2"] && r.Session.SessionId != ids["idle3"]).ToArray() };
        var text = Chip(Build(only, LiveChipSamples.Shipped()), LiveChipKind.Idle).Text;
        Assert.Matches(new Regex("^SPID [0-9]+ \\(LssIdleHolder\\) idle [0-9]+ s, transaction open [0-9]+ s$"), text);
        var noTran = LiveChipSamples.Edit(only, ids["idle1"], r => r with { TranBeginTime = null });
        Assert.EndsWith(", transaction age not reported", Chip(Build(noTran, LiveChipSamples.Shipped()), LiveChipKind.Idle).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void M8_two_backups_and_M3_no_percent_and_G4L_a_linux_server()
    {
        var (s0, ids) = LiveChipSamples.Captured();
        var bk = s0.Rows.Single(r => r.Session.SessionId == ids["backup"]);
        var second = bk with { Session = bk.Session with { SessionId = 9001 }, Request = bk.Request! with { StartTime = bk.Request.StartTime.AddSeconds(5) }, PercentComplete = null };
        var two = s0 with { Rows = s0.Rows.Append(second).ToArray() };
        Assert.StartsWith("2 backups running; longest ", Chip(Watched(two, LiveChipSamples.Shipped()), LiveChipKind.Maint).Text, StringComparison.Ordinal);
        var none = LiveChipSamples.Edit(s0, ids["backup"], r => r with { PercentComplete = null });
        Assert.DoesNotContain("%", Chip(Watched(none, LiveChipSamples.Shipped()), LiveChipKind.Maint).Text, StringComparison.Ordinal);
        // G4L (HAND-MADE: no Linux instance here; UNTESTED live): never the word Windows.
        var linux = s0 with { IsLinux = true, Chk = new LiveChkReading(LiveReadStatus.Read, null, true, false, LiveReadStatus.Read, null, 1) };
        Assert.Equal("Memory pressure: the operating system reports low physical memory", Chip(Build(linux, LiveChipSamples.Shipped()), LiveChipKind.MemPressure).Text);
    }

    [Fact]
    public void PR_M5n_no_maint_chip_carries_the_database_name()
    {
        // Small-gate correction SG1 (mutation PR-M5n: the row's database_name copied into the chip's text, RED). The capture's
        // backup row says the scratch database (positive control); no field or text of the drawn chip carries it.
        var (s, ids) = LiveChipSamples.Captured();
        var db = s.Rows.Single(r => r.Session.SessionId == ids["backup"]).DatabaseName;
        Assert.False(string.IsNullOrEmpty(db));
        var chip = Chip(Watched(s, LiveChipSamples.Shipped()), LiveChipKind.Maint);
        foreach (var field in new[] { chip.Text, chip.Class, chip.Key, chip.SpokenLevel })
            Assert.DoesNotContain(db!, field, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(typeof(LiveChip).GetProperties(), p => p.Name.Contains("Database", StringComparison.Ordinal));
    }

    [Fact]
    public void SG3_M10c_a_run_the_page_did_not_watch_start_says_at_least()
    {
        // Small-gate correction SG3 (row M10c): the run reaches the ring's oldest sample, so the age is a lower bound and the
        // chip says so; watched from its start (row M10a: a sample before it without the backup) it says the span alone.
        var (s, ids) = LiveChipSamples.Captured();
        var pct = s.Rows.Single(r => r.Session.SessionId == ids["backup"]).PercentComplete is { } p && p > 0 ? ((int)Math.Floor(p)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%, " : "";
        var spid = " (SPID " + ids["backup"].ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
        Assert.Equal("Backup running: " + pct + "at least 12 s" + spid, Chip(Watched(s, LiveChipSamples.Shipped()), LiveChipKind.Maint).Text);
        var fromStart = LiveChipSamples.Watched(s, 14, (t, e) => t == 14 ? LiveChipSamples.Without(e, ids["backup"]) : e);
        Assert.Equal("Backup running: " + pct + "12 s" + spid, Chip(Build(s, fromStart, s.ServerUtc, LiveChipSamples.Shipped()), LiveChipKind.Maint).Text);
    }

    [Fact]
    public void A11y_every_chip_says_its_level_word_to_a_screen_reader()
    {
        // The border colour is the eye's only cue to the level, so every chip carries the level word for a screen reader
        // (LiveChips.razor draws SpokenLevel in a visually-hidden span before the text). For EACH coloured level (enumerated, not
        // listed): a chip of that level says "<word>: ", and the words differ. Mutation PR-A11y: the word dropped (RED).
        var (s, ring, rules, tiles) = LiveChipSamples.Busy();
        var strip = Build(s, ring, s.ServerUtc, rules, tiles);
        var drawn = new Dictionary<string, LiveTileLevel>(StringComparer.Ordinal)
        {
            ["live-chip " + LiveChipLayout.LevelClass(LiveTileLevel.Warning)] = LiveTileLevel.Warning,
            ["live-chip " + LiveChipLayout.LevelClass(LiveTileLevel.Critical)] = LiveTileLevel.Critical,
        };
        var coloured = Enum.GetValues<LiveTileLevel>().Where(l => l != LiveTileLevel.None).ToList();
        Assert.Equal(coloured.OrderBy(l => l), drawn.Values.OrderBy(l => l));
        foreach (var level in coloured)
        {
            var chips = strip.Chips.Where(c => drawn[c.Class] == level).ToList();
            Assert.NotEmpty(chips);   // positive control: the Busy strip draws both levels (memory pressure red, tempdb amber)
            Assert.All(chips, c => Assert.Equal(level.ToString().ToLowerInvariant() + ": ", c.SpokenLevel));
        }
        Assert.Equal("warning", LiveChipLayout.LevelWord(LiveTileLevel.Warning));
        Assert.Equal("critical", LiveChipLayout.LevelWord(LiveTileLevel.Critical));
        var razor = File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Components", "Shared", "LiveChips.razor"));
        // TRIPWIRE (characters over the component), not the guarantee: both chip tags draw the word in a visually hidden span.
        Assert.Equal(2, Regex.Matches(razor, Regex.Escape("<span class=\"visually-hidden\">@c.SpokenLevel</span>@c.Text")).Count);
    }

    // ── the muted line (C3; rows OWN, G5, S3, S4, A3, T1, T3, S7) ──

    [Fact]
    public void Acceptance_10_shape_a_connect_only_login_names_the_three_things_it_could_not_check()
    {
        // The REAL CONNECT-SQL-only capture: cpu_count NULL, no session rows, both chk reads refused with error 300.
        var (s, _) = LiveChipSamples.Captured("new2022-connectonly", 1);
        Assert.NotNull(s.Chk);
        Assert.Equal(300, s.Chk!.MemoryError);
        Assert.Equal(300, s.Chk.TempdbError);
        var strip = Build(s, LiveChipSamples.Shipped());
        Assert.Empty(strip.Chips);
        Assert.Equal(new[] { "Could not check: other sessions (this login sees only its own); memory pressure (needs VIEW SERVER STATE); tempdb space (needs VIEW SERVER STATE)." },
            strip.Notes.ToArray());
    }

    [Fact]
    public void PR_S3_a_failed_tempdb_read_is_said_and_S4_no_size_is_said()
    {
        // Mutation PR-S3: the tempdb could-not-check drawn as nothing (RED). One value of the real chk reading edited.
        var (s0, _) = LiveChipSamples.Captured();
        var failed = s0 with { Chk = s0.Chk! with { TempdbStatus = LiveReadStatus.Failed, TempdbError = 1222, TempdbPercent = null } };
        Assert.Equal(new[] { "Could not check: tempdb space (error 1222)." }, Build(failed, LiveChipSamples.Shipped()).Notes.ToArray());
        var noSize = s0 with { Chk = s0.Chk! with { TempdbPercent = null } };
        Assert.Equal(new[] { "Could not check: tempdb space (no size reported)." }, Build(noSize, LiveChipSamples.Shipped()).Notes.ToArray());
    }

    [Fact]
    public void PR_T1_every_chip_alert_turned_off_draws_no_chip_and_says_so()
    {
        // each slot off in turn on the Busy sample, which draws all three kinds when on.
        var (s, ring, rules, tiles) = LiveChipSamples.Busy();
        var kindOf = new Dictionary<string, LiveChipKind>
        {
            ["cpu_os_usage"] = LiveChipKind.Cpu, ["tempdb_space_used"] = LiveChipKind.Tempdb, ["os_paging"] = LiveChipKind.MemPressure,
        };
        Assert.Equal(LiveChipRules.AlertIds.OrderBy(x => x), kindOf.Keys.OrderBy(x => x));
        for (int i = 0; i < LiveChipRules.AlertIds.Count; i++)
        {
            var off = i switch
            {
                0 => rules with { CpuOsUsage = rules.CpuOsUsage! with { Enabled = false } },
                1 => rules with { TempdbSpaceUsed = rules.TempdbSpaceUsed! with { Enabled = false } },
                _ => rules with { OsPaging = rules.OsPaging! with { Enabled = false } },
            };
            var a = off.Alerts[i]!;
            Assert.Equal(LiveChipRules.AlertIds[i], a.Id);
            var strip = Build(s, ring, s.ServerUtc, off, tiles);
            Assert.DoesNotContain(strip.Chips, c => c.Kind == kindOf[a.Id]);
            Assert.Contains(strip.Chips, c => c.Kind == kindOf[LiveChipRules.AlertIds[(i + 1) % 3]]);   // positive control: the others still draw
            Assert.Contains("Not checked: " + a.Name + " is turned off.", strip.Notes);
        }
        // T3: the alert store not loaded: no chip of the three, the 4a sentence once. T4: learned limits add no text.
        var unloaded = Build(s, ring, s.ServerUtc, LiveChipRules.None, tiles);
        Assert.DoesNotContain(unloaded.Chips, c => c.Kind is LiveChipKind.Cpu or LiveChipKind.Tempdb or LiveChipKind.MemPressure);
        Assert.Single(unloaded.Notes, n => n == LiveTileLayout.ThresholdsNotLoaded);
        Assert.Empty(Build(s, ring, s.ServerUtc, rules with { LearnedLimits = true }, tiles).Notes);
        // T2: warning and critical both null: no chip, no text.
        var nulls = rules with { TempdbSpaceUsed = rules.TempdbSpaceUsed! with { Warning = null, Critical = null } };
        var t2 = Build(s, ring, s.ServerUtc, nulls, tiles);
        Assert.DoesNotContain(t2.Chips, c => c.Kind == LiveChipKind.Tempdb);
        Assert.Empty(t2.Notes);
    }

    [Fact]
    public void S7_no_chk_reading_yet_says_checking_once()
    {
        var (s0, _) = LiveChipSamples.Captured("new2022", 3);   // the real not-due capture: no chk reading
        Assert.Null(s0.Chk);
        Assert.Equal(new[] { LiveChipLayout.NotReadYetText }, Build(s0, LiveChipSamples.Shipped()).Notes.ToArray());
    }

    // ── the AG chip (R7; rows A1 to A3, T1a, T3a) and the shown time (N2a) ──

    [Fact]
    public void PR_A2_the_AG_chip_takes_the_tiles_level_and_A1_HADR_off_draws_nothing()
    {
        // Mutation PR-A2: the AG chip's level from a comparison of its own (RED: the moved threshold leaves the tile uncoloured).
        var s = LiveTileSamples.At(0, LiveChipSamples.AgBehind(340));
        var rules = LiveChipSamples.Shipped() with { TempdbSpaceUsed = null, OsPaging = null };   // the sample carries no chk reading
        var chip = Chip(Build(s, new[] { s }, s.ServerUtc, rules), LiveChipKind.Ag);
        Assert.Equal("live-chip live-chip-warning", chip.Class);
        Assert.EndsWith(", 340 MB to send and redo", chip.Text, StringComparison.Ordinal);
        var moved = LiveTileSamples.Defaults() with { AgSyncBehind = LiveTileSamples.Alert("ag_sync_behind", 400, 500) };
        Assert.DoesNotContain(Build(s, new[] { s }, s.ServerUtc, rules, moved).Chips, c => c.Kind == LiveChipKind.Ag);
        var critical = LiveTileSamples.Defaults() with { AgSyncBehind = LiveTileSamples.Alert("ag_sync_behind", 100, 300) };
        Assert.Equal("live-chip live-chip-critical", Chip(Build(s, new[] { s }, s.ServerUtc, rules, critical), LiveChipKind.Ag).Class);
        // T1a and T3a: an AG alert off, or the tile rules not loaded: no AG chip and no chip-strip text (the tiles say it).
        var off = LiveTileSamples.Defaults() with { AgSyncBehind = LiveTileSamples.Alert("ag_sync_behind", 100, 500, enabled: false) };
        var t1a = Build(s, new[] { s }, s.ServerUtc, rules, off);
        Assert.DoesNotContain(t1a.Chips, c => c.Kind == LiveChipKind.Ag);
        Assert.DoesNotContain(t1a.Notes, n => n.Contains("ag_sync_behind", StringComparison.Ordinal));
        Assert.DoesNotContain(Build(s, new[] { s }, s.ServerUtc, rules, LiveTileRules.None).Chips, c => c.Kind == LiveChipKind.Ag);
        // A1: NEW2022 (HADR off, the real capture through LiveTileMath): no AG chip, no text.
        var b = LiveSampleFixtures.Batch("new2022", 1);
        var ten = TimeSpan.FromSeconds(10);
        var hadrOff = LiveTileSamples.At(0, LiveTileMath.Next(LiveTileState.Empty, b.TileRead, b.ServerUtc, b.MsTicks, 2, ten, ten).Tiles);
        Assert.Equal(LiveTileReadStatus.Off, hadrOff.Tiles!.AgStatus);
        var a1 = Build(hadrOff, new[] { hadrOff }, hadrOff.ServerUtc, rules);
        Assert.DoesNotContain(a1.Chips, c => c.Kind == LiveChipKind.Ag);
        Assert.Empty(a1.Notes);
    }

    [Fact]
    public void PR_A2w_two_coloured_replicas_give_ONE_AG_chip_the_worst()
    {
        // Row A2b (rest-gate ruling SG13; mutation PR-A2w: the selection replaced by "first coloured", RED). Two remote replicas
        // coloured at the shown time, in both orders: one warning (340 MB) and one critical (600 MB, over ag_sync_behind's
        // shipped critical 500) give ONE AG chip, the critical one; two at one level (150 MB and 340 MB, both warning) give the
        // one with the larger send-plus-redo MB.
        var rules = LiveChipSamples.Shipped() with { TempdbSpaceUsed = null, OsPaging = null };   // the sample carries no chk reading
        var uncoloured = "live-tile live-tile-" + LiveTileLayout.LevelClass(LiveTileLevel.None);
        foreach (var (other, third, level, worst, mb) in new[]
        {
            (340L, 600L, "critical", "THIRD", "600"), (600L, 340L, "critical", "OTHER", "600"),
            (150L, 340L, "warning", "THIRD", "340"), (340L, 150L, "warning", "OTHER", "340"),
        })
        {
            var s = LiveTileSamples.At(0, LiveChipSamples.AgTwoBehind(other, third));
            // Positive control: the tile strip colours both replicas at the same time.
            Assert.Equal(2, LiveTileLayout.Build(new[] { s }, s.ServerUtc, LiveTileSamples.Defaults()).Replicas.Count(r => r.TileClass != uncoloured));
            var chip = Chip(Build(s, new[] { s }, s.ServerUtc, rules), LiveChipKind.Ag);   // Assert.Single: ONE AG chip
            Assert.Equal("live-chip live-chip-" + level, chip.Class);
            Assert.Contains("/ " + worst + ", ", chip.Text, StringComparison.Ordinal);
            Assert.EndsWith(", " + mb + " MB to send and redo", chip.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PR_A3_a_failed_AG_read_is_said_once()
    {
        // Mutation PR-A3: the AG read error drawn as no text (RED).
        var t = LiveTileSamples.Ag() with { AgStatus = LiveTileReadStatus.Failed, AgError = 1222, Replicas = Array.Empty<LiveAgReplica>() };
        var s = LiveTileSamples.At(0, t);
        var rules = LiveChipSamples.Shipped() with { TempdbSpaceUsed = null, OsPaging = null };   // the sample carries no chk reading
        Assert.Equal(new[] { "Could not check: availability groups (error 1222)." }, Build(s, new[] { s }, s.ServerUtc, rules).Notes.ToArray());
        // Row A3b (rest-gate ruling SG15): the AG read refused for permission (ag_status 4, NotPermitted): no AG chip and no
        // chip-strip entry; the tile strip's AgNotPermitted sentence says it once (as T1a, T3a).
        var refused = LiveTileSamples.At(0, LiveTileSamples.Ag() with { AgStatus = LiveTileReadStatus.NotPermitted, AgError = null, Replicas = Array.Empty<LiveAgReplica>() });
        var a3b = Build(refused, new[] { refused }, refused.ServerUtc, rules);
        Assert.DoesNotContain(a3b.Chips, c => c.Kind == LiveChipKind.Ag);
        Assert.Empty(a3b.Notes);
    }

    [Fact]
    public void PR_N2a_live_with_a_gap_last_the_AG_chip_stays_at_the_tiles_time()
    {
        // newest Data sample's time. The AG chip stays (the tile beside it is coloured too). At Shown?.ServerUtc (null) it
        // would vanish: the page binding is pinned by LiveSampleMathTests.X3_the_bubbles_take_the_sample_on_show (mutation
        // PR-N2a: ShownUtc="@(Shown?.ServerUtc)", RED there).
        var data = LiveTileSamples.At(0, LiveChipSamples.AgBehind(340));
        var gap = new LiveSample { Kind = LiveSampleKind.Gap, Server = LiveChipSamples.Server, GapReason = LiveGapReason.Timeout };
        var ring = new[] { data, gap };
        Assert.Single(Build(null, ring, data.ServerUtc, LiveChipSamples.Shipped()).Chips, c => c.Kind == LiveChipKind.Ag);
        Assert.Same(LiveChipStrip.Empty, Build(null, ring, null, LiveChipSamples.Shipped()));
    }


    private static readonly IReadOnlyDictionary<LiveChipKind, Func<LiveChipStrip>> Absent = new Dictionary<LiveChipKind, Func<LiveChipStrip>>
    {
        [LiveChipKind.Cpu] = () => { var (s, r, _, t) = LiveChipSamples.Busy(); return Build(s, r, s.ServerUtc, LiveChipSamples.Shipped() with { CpuOsUsage = LiveChipSamples.Alert("cpu_os_usage", "OS CPU Usage", 99, 99.5) }, t); },
        [LiveChipKind.Idle] = () => { var (s, _) = LiveChipSamples.Captured(); return Build(s with { Rows = s.Rows.Where(r => r.Request != null || r.OpenTransactionCount == 0).ToArray() }, LiveChipSamples.Shipped()); },
        [LiveChipKind.MemGrant] = () => Build(LiveChipSamples.Captured().Sample, LiveChipSamples.Shipped()),
        [LiveChipKind.Maint] = () => { var (s, _) = LiveChipSamples.Captured(); return Build(s with { Rows = s.Rows.Where(r => LiveChipMath.MaintWordOf(r.Request?.Command) == null).ToArray() }, LiveChipSamples.Shipped()); },
        [LiveChipKind.MemPressure] = () => Build(LiveChipSamples.Captured().Sample, LiveChipSamples.Shipped()),   // G6: the real reading, both signals 0
        [LiveChipKind.Tempdb] = () => Build(LiveChipSamples.Captured().Sample, LiveChipSamples.Shipped()),        // the real reading, far under 80
        [LiveChipKind.Ag] = () => { var s = LiveTileSamples.At(0, LiveChipSamples.AgBehind(10)); return Build(s, new[] { s }, s.ServerUtc, LiveChipSamples.Shipped()); },
    };

    [Fact]
    public void C6b_every_chip_kind_has_words_an_order_and_a_fixture_each_way()
    {
        // STRUCTURE (reflection over LiveChipKind; no hand list of members decides the set): each value has a position in
        // LiveChipLayout.Order, words that are not the fallback, a fixture that draws it (the Busy sample) and one where it is
        // absent (the dictionary above, whose keys must be every value).
        var (s, ring, rules, tiles) = LiveChipSamples.Busy();
        var busy = Build(s, ring, s.ServerUtc, rules, tiles);
        var kinds = Enum.GetValues<LiveChipKind>();
        Assert.Equal(kinds.OrderBy(k => k), LiveChipLayout.Order.OrderBy(k => k));
        Assert.Equal(kinds.OrderBy(k => k), Absent.Keys.OrderBy(k => k));
        foreach (var k in kinds)
        {
            var chip = Chip(busy, k);
            Assert.False(string.IsNullOrEmpty(chip.Text));
            Assert.NotEqual("Unknown chip.", chip.Text);
            Assert.DoesNotContain(Absent[k]().Chips, c => c.Kind == k);
        }
    }

    [Fact]
    public void C6b_every_gap_source_has_a_text_and_a_fixture()
    {
        // STRUCTURE (reflection over LiveChipGapSource): every value has a fixture whose strip says it, and no two say the same.
        var (s0, ids) = LiveChipSamples.Captured();
        var rules = LiveChipSamples.Shipped();
        var fixtures = new Dictionary<LiveChipGapSource, (LiveChipStrip Strip, string Says)>
        {
            [LiveChipGapSource.OtherSessions] = (Build(LiveChipSamples.Captured("new2022-connectonly", 1).Sample, rules), "other sessions (this login sees only its own)"),
            [LiveChipGapSource.IdleAgeUnknown] = (Build(LiveChipSamples.Edit(s0, ids["idle1"], r => r with { LastRequestEndTime = null }), rules), "been idle (not reported)"),
            [LiveChipGapSource.MemoryPressure] = (Build(s0 with { Chk = s0.Chk! with { MemoryStatus = LiveReadStatus.Failed, MemoryError = 300 } }, rules), "memory pressure (needs VIEW SERVER STATE)"),
            [LiveChipGapSource.TempdbSpace] = (Build(s0 with { Chk = s0.Chk! with { TempdbStatus = LiveReadStatus.Failed, TempdbError = 300 } }, rules), "tempdb space (needs VIEW SERVER STATE)"),
            [LiveChipGapSource.Ag] = (Build(LiveTileSamples.At(0, LiveTileSamples.Ag() with { AgStatus = LiveTileReadStatus.Failed, AgError = 976 }), new[] { LiveTileSamples.At(0, LiveTileSamples.Ag() with { AgStatus = LiveTileReadStatus.Failed, AgError = 976 }) }, LiveTileSamples.T0, rules), "availability groups (error 976)"),
            [LiveChipGapSource.AlertOff] = (Build(s0, rules with { OsPaging = rules.OsPaging! with { Enabled = false } }), "Not checked: Memory Pressure Signal is turned off."),
            [LiveChipGapSource.ThresholdsNotLoaded] = (Build(s0, LiveChipRules.None), LiveTileLayout.ThresholdsNotLoaded),
            [LiveChipGapSource.NotReadYet] = (Build(LiveChipSamples.Captured("new2022", 3).Sample, rules), LiveChipLayout.NotReadYetText),
        };
        Assert.Equal(Enum.GetValues<LiveChipGapSource>().OrderBy(x => x), fixtures.Keys.OrderBy(x => x));
        foreach (var (source, (strip, says)) in fixtures)
            Assert.True(strip.Notes.Any(n => n.Contains(says, StringComparison.Ordinal)), source + ": the strip does not say \"" + says + "\" (" + string.Join(" | ", strip.Notes) + ")");
    }

    [Fact]
    public void C6b_every_level_maps_through_one_class_and_the_coloured_ones_have_a_css_rule()
    {
        // The class map by enumeration; the CSS half reads CHARACTERS (a tripwire, not the guarantee).
        var css = File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "wwwroot", "css", "SessionsTimeline.css"));
        var classes = Enum.GetValues<LiveTileLevel>().Select(LiveChipLayout.LevelClass).ToList();
        Assert.Equal(classes.Count, classes.Distinct(StringComparer.Ordinal).Count());
        foreach (var level in new[] { LiveTileLevel.Warning, LiveTileLevel.Critical })
            Assert.Matches(new Regex("\\." + Regex.Escape(LiveChipLayout.LevelClass(level)) + "\\s*\\{[^}]*border-left-color"), css);
        Assert.Contains(".live-chip-gap", css, StringComparison.Ordinal);
    }


    [Fact]
    public void C6c_every_alert_on_a_chip_measure_is_used_or_reasoned()
    {
        var used = LiveChipRules.AlertIds.ToHashSet(StringComparer.Ordinal);
        var reasoned = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cpu_sql_usage"] = "SQL's own share: R2's comparison, not a threshold",
            ["processor_under_utilization"] = "a low-CPU alert, no chip",
            ["tempdb_version_store"] = "version store MB, not percent full",
            ["os_memory_usage"] = "percent in use, not the low-memory signal",
            ["sql_memory_usage"] = "percent in use, not the low-memory signal",
        };
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Config", "alert-definitions.json")));
        var onMeasures = doc.RootElement.GetProperty("alerts").EnumerateArray()
            .Where(a => a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String
                        && Regex.IsMatch(q.GetString()!, "SystemIdle|ProcessUtilization|dm_db_file_space_usage|dm_os_sys_memory|dm_os_process_memory|RESOURCE_SEMAPHORE|dm_exec_query_memory_grants|open_transaction_count|percent_complete"))
            .Select(a => a.GetProperty("id").GetString()!).ToList();
        Assert.Equal(8, onMeasures.Count);
        foreach (var id in onMeasures) Assert.True(used.Contains(id) ^ reasoned.ContainsKey(id), id + " is not classed (used or reasoned)");
        Assert.All(used, id => Assert.Contains(id, onMeasures));
        Assert.All(reasoned.Keys, id => Assert.Contains(id, onMeasures));
    }


    [Fact]
    public void C2_H1_the_tempdb_read_is_the_shipped_alerts_expression()
    {
        // TRIPWIRE (characters over the batch text and the shipped alert's query), not the guarantee: the chip and the alert
        // read the same measure. Mutation: the batch's expression edited (RED).
        const string expression = "SUM(CAST(allocated_extent_page_count AS FLOAT)) * 100.0 / NULLIF(SUM(CAST(total_page_count AS FLOAT)), 0)";
        const string view = "tempdb.sys.dm_db_file_space_usage";
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Config", "alert-definitions.json")));
        var q = doc.RootElement.GetProperty("alerts").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "tempdb_space_used").GetProperty("query").GetString()!;
        foreach (var text in new[] { q, LiveSessionSampler.TickBatchSql })
        {
            Assert.Contains(expression, text, StringComparison.Ordinal);
            Assert.Contains(view, text, StringComparison.Ordinal);
        }
    }

    // ── which memory signal is which (gate finding GF3, brief row G4t) ──

    [Fact]
    public void G4t_the_memory_read_takes_each_signal_from_its_own_column()
    {
        // TRIPWIRE (characters over the batch text and the shipped os_paging query), not the guarantee. Mutation PR-G4t: the two
        // columns swapped in TickBatchSql's memory read (RED). Both live instances report both signals 0, so a live run cannot
        // see a swap. low_signal = sys.dm_os_sys_memory.system_low_memory_signal_state (the layout says "Windows" or "the
        // operating system"); process_low = sys.dm_os_process_memory.process_physical_memory_low (the layout says "SQL Server");
        // in that column order, the same two columns the shipped os_paging alert reads.
        const string read = "INSERT @chk (kind, status, error, low_signal, process_low, value) EXEC sys.sp_executesql N'SELECT 1, 1, NULL, "
            + "m.system_low_memory_signal_state, p.process_physical_memory_low, NULL FROM sys.dm_os_sys_memory AS m CROSS JOIN sys.dm_os_process_memory AS p;";
        Assert.Contains(read, LiveSessionSampler.TickBatchSql, StringComparison.Ordinal);
        Assert.Equal(new[] { "low_signal", "process_low" }, LiveSessionSampler.ChkColumns[3..5]);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Config", "alert-definitions.json")));
        var q = doc.RootElement.GetProperty("alerts").EnumerateArray().Single(a => a.GetProperty("id").GetString() == "os_paging").GetProperty("query").GetString()!;
        foreach (var part in new[] { "sm.system_low_memory_signal_state", "sys.dm_os_sys_memory AS sm", "pm.process_physical_memory_low", "sys.dm_os_process_memory AS pm" })
            Assert.Contains(part, q, StringComparison.Ordinal);

        // Brief row G4r (gate finding RG1): set 8's reader takes ordinal 3 (low_signal) into the tuple's Low and ordinal 4
        // (process_low) into Process, the order of ChkColumns. Still a TRIPWIRE over the source text, not the guarantee (a
        // reader seam driven by a fake data reader would be; that is new product code). Mutation PR-G4r: the two Bit(r, n)
        // ordinals swapped in the reader (RED).
        var src = File.ReadAllText(Path.Combine(LiveTileSamples.RepoRoot(), "Data", "Services", "LiveSessionSampler.cs"));
        const string reader = "Bit(r, 3) == true, Bit(r, 4) == true";
        int set8 = src.IndexOf("NextSetAsync(r, ChkColumns", StringComparison.Ordinal);
        Assert.True(set8 >= 0, "set 8's NextSetAsync(r, ChkColumns ...) line is gone");
        int at = src.IndexOf(reader, StringComparison.Ordinal);
        Assert.True(at > set8, $"set 8's reader must take '{reader}' after its NextSetAsync line (found at {at}, set 8 at {set8})");
        Assert.Equal(-1, src.IndexOf(reader, at + reader.Length, StringComparison.Ordinal));
    }

    [Fact]
    public void G4m_a_low_signal_row_alone_is_the_Windows_signal_through_the_mapper_and_the_layout()
    {
        // Gate finding GF3: the chk row the batch sends with low_signal 1, process_low 0 (HAND-MADE: neither signal can be forced
        // on a shared box) through THE mapper (ChkOf) to the chip text.
        var chk = LiveSessionSampler.ChkOf(new[] { ((int)LiveSessionSampler.ChkKindMemory, (int)LiveSessionSampler.ChkStatusRead, (int?)null, true, false, (double?)null) })!;
        Assert.Equal(LiveReadStatus.Read, chk.MemoryStatus);
        Assert.True(chk.LowSignal);
        Assert.False(chk.ProcessLow);
        var (s0, _) = LiveChipSamples.Captured();
        Assert.False(s0.IsLinux);   // positive control: the NEW2022 capture is Windows
        Assert.Equal("Memory pressure: Windows reports low physical memory", Chip(Build(s0 with { Chk = chk }, LiveChipSamples.Shipped()), LiveChipKind.MemPressure).Text);
        var process = LiveSessionSampler.ChkOf(new[] { ((int)LiveSessionSampler.ChkKindMemory, (int)LiveSessionSampler.ChkStatusRead, (int?)null, false, true, (double?)null) })!;
        Assert.Equal("Memory pressure: SQL Server reports low physical memory", Chip(Build(s0 with { Chk = process }, LiveChipSamples.Shipped()), LiveChipKind.MemPressure).Text);
    }
}
