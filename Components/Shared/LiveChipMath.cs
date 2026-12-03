/* In the name of God, the Merciful, the Compassionate */

// Lane live-timeline-chips-4b (step 4b of the Live Sessions timeline; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4b-live-timeline-chips.md, 4.2, invariants C1 to C6, rulings R2 to R6,
// critic rulings C1-H5, C1-M3, C1-M5, C1-M6, C1-M7, C2-H1, C2-M1, C2-M2, C2-M3, C3-H1, C3-H3, C3-M1, C3-M2, C3-M4, C3-M5; small-gate
// corrections SG1, SG2, SG3; rest-builder stop ruling SG10). PURE: the chips of the sample on show, from the ring only (C2: no
// server read). The words, classes and order are LiveChipLayout's; this type returns facts (counts, ages in seconds, the session
// row, levels), never text. Tests: LiveChipMathTests (rows I1 to I11, OWN, G1 to G6, G4L, M1 to M9, M10a to M10g with M10d1, K1
// to K3, C1r to C4r, S1 to S8, A1 to A3, T1 to T5, N1, N2a, N2b, N4, P) and LiveChipLayoutTests.

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>Which chip (design item 2). Every value has a words row, an order position and a present and an absent fixture (census 6(b), LiveChipLayoutTests.C6b_every_chip_kind_has_words_an_order_and_a_fixture_each_way).</summary>
    public enum LiveChipKind : byte { Cpu, Idle, MemGrant, Maint, MemPressure, Tempdb, Ag }

    /// <summary>
    /// (Backup running, Log backup running, DBCC running, Index maintenance running, Index build running). Every DBCC-family
    /// command string is <see cref="LiveMaintWord.Dbcc"/>: SQL reports a bare "DBCC" for CHECKDB, CHECKTABLE and ALTER INDEX REORGANIZE
    /// alike (P2), so a CHECKDB keeps one chip through its phases (row M6). Every ALTER INDEX-family string is
    /// <see cref="LiveMaintWord.IndexMaintenance"/> (ruling SG12): SQL reports "ALTER INDEX" for a rebuild and for the first
    /// moments of a reorganise (P2 re-made by tight poll), so a reorganise reads "Index maintenance running", then "DBCC running".
    /// Which command strings give which word is <see cref="LiveChipMath.MaintWordOf"/> (small-gate correction SG2: a RULE for DBCC
    /// and ALTER INDEX, exact strings for the rest), pinned to the P2 records by
    /// LiveChipMathTests.C6a_the_maint_commands_are_exactly_the_p2_records.
    /// </summary>
    public enum LiveMaintWord : byte { Backup, LogBackup, Dbcc, IndexMaintenance, IndexBuild }

    /// <summary>What a muted entry is about (C3: could not check, not checked, not read yet). Every value has a text row and a fixture (census 6(b)).</summary>
    public enum LiveChipGapSource : byte
    {
        OtherSessions,
        /// <summary>Row I5: a sleeping session holds a transaction but its idle age is not known (no or a far-past last request end).</summary>
        IdleAgeUnknown,
        /// <summary>Rows G5, G5b: the memory-signal read failed (<see cref="LiveChipGap.Error"/>; 300: needs VIEW SERVER STATE).</summary>
        MemoryPressure,
        /// <summary>Rows S3, S3b, S4: the tempdb read failed (its error), or it reported no size (Error null).</summary>
        TempdbSpace,
        /// <summary>Row A3: the AG read failed (once; the tile strip says it too).</summary>
        Ag,
        /// <summary>Row T1: an alert of <see cref="LiveChipRules.AlertIds"/> is turned off (<see cref="LiveChipGap.Name"/>: its name).</summary>
        AlertOff,
        /// <summary>Row T3: <see cref="LiveChipRules.Loaded"/> false (the text is LiveTileLayout.ThresholdsNotLoaded).</summary>
        ThresholdsNotLoaded,
        /// <summary>Rows S7, S8: no chk reading at or before the time on show, or the newest is older than <see cref="LiveChipMath.ChkMaxAge"/>.</summary>
        NotReadYet,
    }

    /// <summary>
    /// One chip as facts. <see cref="Count"/>: the sessions (IDLE, MAINT of this word) or the requests waiting (MEM grant).
    /// <see cref="Session"/>: the chip's session (IDLE: the longest idle; MAINT: the longest running; a click selects it);
    /// null for CPU and MEM grant. Ages are whole seconds on the server's clock (C5); <see cref="TranAgeSeconds"/> null:
    /// "transaction age not reported" (row I4). <see cref="Percent"/>: percent_complete floored, null when the command reports
    /// none (row M3). <see cref="WaitMs"/>: the longest RESOURCE_SEMAPHORE wait. CPU: the ring record's machine, SQL Server
    /// and everything-else percents. A MAINT chip carries NO database name (small-gate correction SG1: database_name is the
    /// request's CURRENT database, the issuing one for a reorganise, msdb at a backup's end; PR-M5n). <see cref="Value"/>:
    /// tempdb percent full (Tempdb) or the replica's send-plus-redo MB (Ag). <see cref="Name"/>: the AG tile's title (Ag).
    /// <see cref="LowSignal"/>, <see cref="ProcessLow"/>, <see cref="IsLinux"/>: the memory pressure chip's two signals and
    /// whether the server is Linux (row G4L: then never the word Windows). <see cref="AgeAtLeast"/> (MAINT, small-gate correction
    /// SG3, row M10c): the run reaches the ring's oldest sample, so the page did not watch it start and the age is a lower bound.
    /// </summary>
    public sealed record LiveChip(LiveChipKind Kind, LiveTileLevel Level, int Count, LiveSessionRow? Session, int? AgeSeconds,
        int? TranAgeSeconds, LiveMaintWord? Word, int? Percent, int? WaitMs, int? MachinePercent, int? SqlPercent, int? OtherPercent,
        double? Value = null, string? Name = null, bool LowSignal = false, bool ProcessLow = false, bool IsLinux = false,
        bool AgeAtLeast = false);

    /// <summary>
    /// One muted entry (C3): never drawn as nothing, never drawn as a chip. <see cref="Count"/>: sessions (IdleAgeUnknown);
    /// <see cref="Error"/>: the error number of a failed read (null on TempdbSpace: no size reported); <see cref="Name"/>: the
    /// turned-off alert's name (AlertOff).
    /// </summary>
    public sealed record LiveChipGap(LiveChipGapSource Source, int Count, int? Error = null, string? Name = null);

    /// <summary>The chips of one shown time and the strip's muted entries; both empty: the strip draws nothing.</summary>
    public sealed record LiveChipSet(IReadOnlyList<LiveChip> Chips, IReadOnlyList<LiveChipGap> Gaps)
    {
        public static readonly LiveChipSet Empty = new(Array.Empty<LiveChip>(), Array.Empty<LiveChipGap>());
    }

    public static class LiveChipMath
    {
        /// <summary>Ruling R4: a MEM grant chip needs one request waiting at least this long on RESOURCE_SEMAPHORE.</summary>
        public const int GrantWaitMinMs = 1000;

        /// <summary>
        /// Ruling R6 as corrected by SG3 and SG10 (row M2): a MAINT chip needs its RUN in the ring to cover at least this long
        /// (<see cref="MaintRun"/>; never the request's start_time, which is the batch's start, row M10).
        /// </summary>
        public const int MaintMinSeconds = 10;

        /// <summary>The grant wait (row G3: RESOURCE_SEMAPHORE_QUERY_COMPILE is compile memory, NOT HERE).</summary>
        public const string GrantWaitType = "RESOURCE_SEMAPHORE";

        /// <summary>
        /// Row I5: a last request end further back than this is the server's "never" (the old page's 10-year guard,
        /// SessionDataService's IdleSec), so the idle age is unknown.
        /// </summary>
        public static readonly TimeSpan IdleAgeNever = TimeSpan.FromDays(3650);

        /// <summary>
        /// Small-gate correction SG2 (row M6): the two words that are a RULE, not a list. A command equal to the key, or
        /// starting with the key and a SPACE, is that word: SQL sends DBCC, DBCC ALLOC CHECK, DBCC SYS CHECK, DBCC TABLE CHECK,
        /// DBCC SSB CHECK, DBCC QDS REPAIR and DBCC CHECKCATALOG through one CHECKDB, ALTER INDEX for a rebuild and for the start
        /// of a reorganise (SG12), and ALTER INDEX (STATMAN) within a rebuild (the small gate's tight poll, both instances); the
        /// space keeps DbccFilesCompact and DbccSpaceReclaim out (row M7).
        /// "ALTER INDEX" here is a match key for the command column SQL reports, never DDL the product sends
        /// (IndexDdlEmissionCensusTests.Frozen holds it with that reason, SR7).
        /// </summary>
        private static readonly (string Key, LiveMaintWord Word)[] MaintRules =
        {
            ("DBCC", LiveMaintWord.Dbcc),
            ("ALTER INDEX", LiveMaintWord.IndexMaintenance),
        };

        /// <summary>
        /// P2 (NEW2022 and OLD2017, 2026-11-28, re-made by tight poll for SG2 and SG12): the words that stay EXACT command strings
        /// (each seen for one statement). "CREATE INDEX" is a match key, never DDL the product sends (IndexDdlEmissionCensusTests.Frozen, SR7).
        /// Census 6(a): LiveChipMathTests.C6a_the_maint_commands_are_exactly_the_p2_records maps every P2 record string through
        /// <see cref="MaintWordOf"/> and pins these keys to the records.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, LiveMaintWord> MaintCommands =
            new Dictionary<string, LiveMaintWord>(StringComparer.OrdinalIgnoreCase)
            {
                ["BACKUP DATABASE"] = LiveMaintWord.Backup,
                ["BACKUP LOG"] = LiveMaintWord.LogBackup,
                ["CREATE INDEX"] = LiveMaintWord.IndexBuild,
            };

        /// <summary>THE word of a dm_exec_requests.command string (SG2), or null when it is none of the three families (row M7).</summary>
        public static LiveMaintWord? MaintWordOf(string? command)
        {
            if (command == null) return null;
            var c = command.Trim();
            foreach (var (key, word) in MaintRules)
                if (string.Equals(c, key, StringComparison.OrdinalIgnoreCase) || c.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase))
                    return word;
            return MaintCommands.TryGetValue(c, out var exact) ? exact : null;
        }

        public static readonly TimeSpan ChkMaxAge = TimeSpan.FromSeconds(120);

        /// <summary>
        /// THE chips for the time on show. <paramref name="shown"/>: the sample the bubbles draw (the page's Shown; null while
        /// Live with a gap or paused last sample, row N2a); the per-tick chips (IDLE, MEM grant, MAINT) read it alone, and only
        /// (CPU, memory pressure, tempdb, AG) resolves at it through ONE resolver,
        /// <see cref="LiveTileMath.At(IReadOnlyList{LiveSample}, DateTime?, Func{LiveSample, bool})"/>. <paramref name="tileRules"/>:
        /// the tiles' own rules; the AG chip takes its level from <see cref="LiveTileLayout.Build"/> at the same time (R7).
        /// </summary>
        public static LiveChipSet For(LiveSample? shown, IReadOnlyList<LiveSample> ring, DateTime? shownUtc, LiveChipRules rules,
            LiveTileRules? tileRules = null)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (rules == null) throw new ArgumentNullException(nameof(rules));
            var chips = new List<LiveChip>();
            var gaps = new List<LiveChipGap>();
            if (!rules.Loaded) gaps.Add(new LiveChipGap(LiveChipGapSource.ThresholdsNotLoaded, 0));
            foreach (var a in rules.Alerts)
                if (a is { Enabled: false }) gaps.Add(new LiveChipGap(LiveChipGapSource.AlertOff, 0, null, a.Name));
            if (Ag(ring, shownUtc, tileRules ?? LiveTileRules.None, gaps) is { } ag) chips.Add(ag);
            if (shownUtc != null) Chk(ring, shownUtc.Value, rules, chips, gaps);
            if (Cpu(ring, shownUtc, rules) is { } cpu) chips.Add(cpu);
            if (shown is { Kind: LiveSampleKind.Data, ServerLocal: not null })
            {
                if (shown.CpuCount == null)
                    gaps.Add(new LiveChipGap(LiveChipGapSource.OtherSessions, 1));   // row OWN: one entry for all three kinds
                else
                    PerTick(shown, ring, chips, gaps);
            }
            return chips.Count == 0 && gaps.Count == 0 ? LiveChipSet.Empty : new LiveChipSet(chips, gaps);
        }

        /// <summary>C5, rows K1, K2: whole seconds from <paramref name="then"/> to the sample's server-local clock, never negative.</summary>
        internal static int SecondsSince(DateTime now, DateTime then) =>
            (int)Math.Max(0, Math.Min(int.MaxValue, Math.Floor((now - then).TotalSeconds)));

        /// <summary>Row I5: the idle age, or null when the server sent no last request end or a far-past one.</summary>
        internal static int? IdleSeconds(LiveSessionRow row, DateTime now) =>
            row.LastRequestEndTime is { } end && now - end < IdleAgeNever ? SecondsSince(now, end) : null;

        /// <summary>
        /// The per-tick chips (IDLE, MEM grant, MAINT) of one Data sample. Every IDLE age is the sample's SERVER-LOCAL clock less a
        /// clock is 13 h ahead of it), never the app's clock. The MAINT age is a span between two samples on ONE clock (SG3,
        /// <see cref="RunSeconds"/>), read from the ring up to the shown sample (C2, C6: no server read).
        /// </summary>
        private static void PerTick(LiveSample shown, IReadOnlyList<LiveSample> ring, List<LiveChip> chips, List<LiveChipGap> gaps)
        {
            var rows = shown.Rows;
            var now = shown.ServerLocal!.Value;
            int? IdleOf(LiveSessionRow r) => IdleSeconds(r, now);
            // IDLE (R3, C9): THE shared rule; one chip for the kind (C3-M5), naming the longest idle session (row I7).
            var idle = rows.Select(r => (Row: r, Idle: IdleOf(r)))
                .Where(x => IdleHolderRule.Shows(x.Row.Request != null, x.Row.SessionStatus, x.Row.OpenTransactionCount, x.Idle))
                .OrderByDescending(x => x.Idle).ThenBy(x => x.Row.Session.SessionId).ToList();
            if (idle.Count > 0)
            {
                var o = idle[0];
                int? tran = o.Row.TranBeginTime is { } tb ? SecondsSince(now, tb) : null;
                chips.Add(new LiveChip(LiveChipKind.Idle, LiveTileLevel.Warning, idle.Count, o.Row, o.Idle, tran, null, null, null, null, null, null));
            }
            // Row I5: a holder whose idle age is unknown is counted in the muted line (the rule's other three parts hold).
            int unknown = rows.Count(r => IdleOf(r) == null
                                          && IdleHolderRule.Shows(r.Request != null, r.SessionStatus, r.OpenTransactionCount, IdleHolderRule.MinSeconds));
            if (unknown > 0) gaps.Add(new LiveChipGap(LiveChipGapSource.IdleAgeUnknown, unknown));

            // MEM grant (R4, C1-M6): every RESOURCE_SEMAPHORE waiter counts once one has waited GrantWaitMinMs (row G1b).
            var waiters = rows.Where(r => r.Request != null && string.Equals(r.WaitType, GrantWaitType, StringComparison.Ordinal)).ToList();
            if (waiters.Count > 0 && waiters.Max(r => r.WaitTimeMs) >= GrantWaitMinMs)
                chips.Add(new LiveChip(LiveChipKind.MemGrant, LiveTileLevel.Warning, waiters.Count, null, null, null, null, null,
                    waiters.Max(r => r.WaitTimeMs), null, null, null));

            // MAINT (R6, C3-M5; SG3, SG10): one chip per word, naming the request of that word with the longest run (rows M8, M9).
            // The floor and the age are the RUN's span in the ring (MaintRun), never start_time (row M10: the batch's start).
            var earlier = EarlierData(ring, shown);
            var maint = rows
                .Where(r => r.Request is { } rq && rq.StartTime != DateTime.MinValue && MaintWordOf(rq.Command) != null)
                .Select(r => (Row: r, Word: MaintWordOf(r.Request!.Command)!.Value, Run: MaintRun(shown, r, earlier)))
                .Select(x => (x.Row, x.Word, Age: x.Run.Seconds, x.Run.AtLeast))
                .Where(x => x.Age >= MaintMinSeconds)
                .GroupBy(x => x.Word)
                .OrderBy(g => g.Key);
            foreach (var g in maint)
            {
                var o = g.OrderByDescending(x => x.Age).ThenBy(x => x.Row.Session.SessionId).First();
                int? pct = o.Row.PercentComplete is { } p && p > 0 ? (int)Math.Floor(p) : null;
                chips.Add(new LiveChip(LiveChipKind.Maint, LiveTileLevel.Warning, g.Count(), o.Row, o.Age, null, g.Key, pct, null, null, null, null,
                    AgeAtLeast: o.AtLeast));   // SG1: no database name
            }
        }

        /// <summary>
        /// SG3 (row M10f): the ring's Data samples BEFORE the shown one, oldest first. The ring is read up to the shown time only;
        /// a newer sample (the cursor moved back) never reaches the run, and nothing here reads the server (C2).
        /// </summary>
        private static List<LiveSample> EarlierData(IReadOnlyList<LiveSample> ring, LiveSample shown)
        {
            if (shown.ServerUtc is not { } at) return new List<LiveSample>();
            return ring.Where(s => s.Kind == LiveSampleKind.Data && s.ServerUtc is { } u && u < at && !ReferenceEquals(s, shown))
                .OrderBy(s => s.ServerUtc).ToList();
        }

        /// <summary>
        /// Small-gate correction SG3 with the rest-builder stop ruling SG10 (rows M10a to M10g): the RUN of <paramref name="row"/>'s
        /// request is the unbroken sequence of ring samples, up to and including <paramref name="shown"/>, in which the session's
        /// request has the same (session_id, request start_time, word). It ends where the lanes draw a break
        /// (<see cref="LiveLaneGeometry.Joined"/> false: THE lanes' rule, so a chip never calls unbroken what the lane draws as
        /// broken, rows M10d and M10d1), where the session or its request is missing, or where start_time (row M10g) or the word
        /// differs. Seconds: the shown sample's time less the run's first sample's time. AtLeast: the run reaches the ring's
        /// oldest sample, so the page did not watch it start (row M10c).
        /// </summary>
        private static (int Seconds, bool AtLeast) MaintRun(LiveSample shown, LiveSessionRow row, IReadOnlyList<LiveSample> earlier)
        {
            var rq = row.Request!;
            var word = MaintWordOf(rq.Command);
            int id = row.Session.SessionId;
            var first = shown;
            var later = shown;
            for (int i = earlier.Count - 1; i >= 0; i--)
            {
                var e = earlier[i];
                if (!LiveLaneGeometry.Joined(e, later)) return (RunSeconds(shown, first), false);
                bool same = false;
                foreach (var r in e.Rows)
                    if (r.Session.SessionId == id && r.Request is { } q && q.StartTime == rq.StartTime && MaintWordOf(q.Command) == word) { same = true; break; }
                if (!same) return (RunSeconds(shown, first), false);
                first = e;
                later = e;
            }
            return (RunSeconds(shown, first), true);
        }

        /// <summary>SG3: whole seconds from the run's first sample to the shown one, both on the server's UTC clock (the clock Joined reads).</summary>
        private static int RunSeconds(LiveSample shown, LiveSample first) =>
            shown.ServerUtc is { } a && first.ServerUtc is { } b ? SecondsSince(a, b) : 0;

        /// <summary>
        /// The CPU chip (R2, C4, C6): the newest ring record at or before <paramref name="shownUtc"/>, through THE resolver;
        /// none when it is older than <see cref="LiveLaneGeometry.MachineJoin"/> (the lane's own "the next record is missing"
        /// span), has no idle figure (row C3r) or there is none (row C4r). Shown when the machine's CPU (100 - idle) breaches
        /// cpu_os_usage's effective threshold AND everything else (machine - SQL Server) is greater than SQL Server's share.
        /// </summary>
        private static LiveChip? Cpu(IReadOnlyList<LiveSample> ring, DateTime? shownUtc, LiveChipRules rules)
        {
            var (sample, _) = LiveTileMath.At(ring, shownUtc, static s => s.MachineCpu is { Count: > 0 });
            if (sample == null || shownUtc is not { } shown) return null;
            LiveMachineCpu? rec = null;
            foreach (var r in sample.MachineCpu!) if (r.ServerUtc <= shown && (rec == null || r.ServerUtc > rec.ServerUtc)) rec = r;
            if (rec?.IdlePercent is not { } idle || shown - rec.ServerUtc > LiveLaneGeometry.MachineJoin) return null;
            int machine = Math.Clamp(100 - idle, 0, 100);
            int other = Math.Max(0, machine - rec.SqlPercent);
            var level = LiveTileLayout.Level(machine, rules.CpuOsUsage);
            if (level == LiveTileLevel.None || other <= rec.SqlPercent) return null;
            return new LiveChip(LiveChipKind.Cpu, level, 0, null, null, null, null, null, null, machine, rec.SqlPercent, other);
        }

        /// <summary>
        /// time on show, no older than <see cref="ChkMaxAge"/> (C6), else ONE "not read yet" entry (S7, S8) when either alert is
        /// on. Memory pressure: the two signals summed, coloured by os_paging's EFFECTIVE thresholds (one signal amber, both
        /// red at the shipped 0 and 1; G4, G4b); a failed read is a muted entry with its error (G5, G5b). Tempdb: percent full
        /// coloured by tempdb_space_used's (S1, S1b, S1c; operator greater_than); a failed read (S3, S3b) or no size (S4) is a
        /// muted entry. An alert turned off or missing draws no chip and no read entry (T1 says it once; T3).
        /// </summary>
        private static void Chk(IReadOnlyList<LiveSample> ring, DateTime shownUtc, LiveChipRules rules, List<LiveChip> chips, List<LiveChipGap> gaps)
        {
            var paging = rules.OsPaging is { Enabled: true } p ? p : null;
            var tempdb = rules.TempdbSpaceUsed is { Enabled: true } t ? t : null;
            if (paging == null && tempdb == null) return;
            var (sample, age) = LiveTileMath.At(ring, shownUtc, static s => s.Chk != null);
            if (sample?.Chk is not { } chk || age > ChkMaxAge)
            {
                gaps.Add(new LiveChipGap(LiveChipGapSource.NotReadYet, 0));
                return;
            }
            if (paging != null)
            {
                if (chk.MemoryStatus == LiveReadStatus.Failed) gaps.Add(new LiveChipGap(LiveChipGapSource.MemoryPressure, 0, chk.MemoryError));
                else if (chk.MemoryStatus == LiveReadStatus.Read)
                {
                    var level = LiveTileLayout.Level((chk.LowSignal ? 1 : 0) + (chk.ProcessLow ? 1 : 0), paging);
                    if (level != LiveTileLevel.None)
                        chips.Add(new LiveChip(LiveChipKind.MemPressure, level, 0, null, null, null, null, null, null, null, null, null,
                            LowSignal: chk.LowSignal, ProcessLow: chk.ProcessLow, IsLinux: sample.IsLinux));
                }
            }
            if (tempdb != null)
            {
                if (chk.TempdbStatus == LiveReadStatus.Failed) gaps.Add(new LiveChipGap(LiveChipGapSource.TempdbSpace, 0, chk.TempdbError));
                else if (chk.TempdbStatus == LiveReadStatus.Read)
                {
                    if (chk.TempdbPercent is not { } v) gaps.Add(new LiveChipGap(LiveChipGapSource.TempdbSpace, 0));   // S4: no size reported
                    else
                    {
                        var level = LiveTileLayout.Level(v, tempdb);
                        if (level != LiveTileLevel.None)
                            chips.Add(new LiveChip(LiveChipKind.Tempdb, level, 0, null, null, null, null, null, null, null, null, null, Value: v));
                    }
                }
            }
        }

        /// <summary>
        /// <see cref="LiveTileLayout.Build"/> gives the replica's tile at the SAME time (never a comparison of its own, PR-A2);
        /// one chip for the worst coloured replica (critical before warning, then the larger send-plus-redo MB). HADR off or no
        /// coloured replica: nothing (A1). The AG read failed: one muted entry (A3). An AG alert off or the tile rules not
        /// loaded: no chip and no text here (the tile strip says it, T1a, T3a).
        /// </summary>
        private static LiveChip? Ag(IReadOnlyList<LiveSample> ring, DateTime? shownUtc, LiveTileRules tileRules, List<LiveChipGap> gaps)
        {
            var (sample, _) = LiveTileMath.At(ring, shownUtc);
            if (sample?.Tiles is not { } t) return null;
            if (t.AgStatus == LiveTileReadStatus.Failed)
            {
                gaps.Add(new LiveChipGap(LiveChipGapSource.Ag, 0, t.AgError));
                return null;
            }
            var drawn = t.Replicas.Where(r => r.Drawn).ToList();
            if (drawn.Count == 0) return null;
            var strip = LiveTileLayout.Build(ring, shownUtc, tileRules);
            LiveChip? best = null;
            for (int i = 0; i < drawn.Count && i < strip.Replicas.Count; i++)
            {
                var level = TileLevel(strip.Replicas[i].TileClass);
                if (level == LiveTileLevel.None) continue;
                double? mb = (drawn[i].MaxDbSendRedoKb ?? drawn[i].MaxDbRedoKb) is { } kb ? kb / 1024 : null;
                var chip = new LiveChip(LiveChipKind.Ag, level, 1, null, null, null, null, null, null, null, null, null, Value: mb, Name: strip.Replicas[i].Title);
                if (best == null || level > best.Level || (level == best.Level && (mb ?? -1) > (best.Value ?? -1))) best = chip;
            }
            return best;
        }

        /// <summary>The level a tile's class carries (LiveTileLayout writes "live-tile live-tile-" + LevelClass(level)).</summary>
        private static LiveTileLevel TileLevel(string tileClass)
        {
            foreach (var l in new[] { LiveTileLevel.Critical, LiveTileLevel.Warning })
                if (tileClass.EndsWith("live-tile-" + LiveTileLayout.LevelClass(l), StringComparison.Ordinal)) return l;
            return LiveTileLevel.None;
        }
    }
}
