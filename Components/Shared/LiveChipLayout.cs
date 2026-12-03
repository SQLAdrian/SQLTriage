/* In the name of God, the Merciful, the Compassionate */

// Lane live-timeline-chips-4b (step 4b of the Live Sessions timeline; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4b-live-timeline-chips.md, 4.2 and 4.4, invariants C3, C4, C8, critic
// rulings C1-M4, C1-M6, C2-H2, C2-M1, C2-M2, C3-H3, C3-H4, C3-M1, C3-M5, C3-M6; small-gate correction SG1). The chip strip's
// layout: the chips LiveChipMath gives for the time on show in, strings and classes out.
//
// INVARIANTS (each with its guard by real name; tests: LiveChipLayoutTests):
//  C2  pure and MEMORY ONLY: the sample on show, the ring, the time on show and the two rule sets in, the strip out; no
//      service, no SQL, no clock (LiveCursorTests.U1_X8_the_cursor_and_the_pages_handlers_reach_no_server_batch walks it).
//  C3  a source that could not be checked says so ONCE in a muted line, never nothing and never a chip
//      (LiveChipLayoutTests.C6b_every_gap_source_has_a_text_and_a_fixture).
//  C8  every string is invariant culture; ages through the ONE formatter SessionTriageOrder.FormatAge; the returned records
//      hold only strings, ints, bools, enums and lists of them (LiveLaneGeometryTests.X7_*, whose LayoutTypes list holds this
//      type, with a de-DE Case row per public static method).
//  SG1 no chip text carries a database name (LiveChipLayoutTests.PR_M5n_no_maint_chip_carries_the_database_name).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// Step 4b: the chip strip for the time on show. Both lists empty: the strip draws nothing (section 1). <see cref="Notes"/>:
    /// the muted entries, each one sentence, in a fixed order (could not check, not checked, thresholds, not read yet).
    /// </summary>
    public sealed record LiveChipStrip(IReadOnlyList<LiveChipView> Chips, IReadOnlyList<string> Notes)
    {
        /// <summary>Nothing to draw.</summary>
        public static readonly LiveChipStrip Empty = new(Array.Empty<LiveChipView>(), Array.Empty<string>());
    }

    /// <summary>
    /// as <see cref="Key"/>, <see cref="RowIndex"/> (into the sample on show's Rows) and <see cref="SessionId"/>, exactly as
    /// LiveBubbleChip, and LiveChips.razor raises OnSelect the way LiveBubbles.razor does. <see cref="SpokenLevel"/>: the level
    /// word a screen reader says before the text ("warning: ", "critical: "; <see cref="LiveChipLayout.LevelWord"/>), drawn in a
    /// visually hidden span, because the colour alone carries the level to the eye
    /// (LiveChipLayoutTests.A11y_every_chip_says_its_level_word_to_a_screen_reader).
    /// </summary>
    public sealed record LiveChipView(LiveChipKind Kind, string Class, string Text, bool Clickable, string Key, int RowIndex, int SessionId,
        string SpokenLevel = "");

    public static class LiveChipLayout
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>4.4: the strip's order of kinds (AG, SPACE, MEM grant then pressure, CPU, IDLE, MAINT); worst level first within each.</summary>
        internal static readonly IReadOnlyList<LiveChipKind> Order = new[]
        {
            LiveChipKind.Ag, LiveChipKind.Tempdb, LiveChipKind.MemGrant, LiveChipKind.MemPressure, LiveChipKind.Cpu, LiveChipKind.Idle, LiveChipKind.Maint,
        };

        /// <summary>The words of each MAINT word: one, and the plural for two or more of it at once (row M8).</summary>
        internal static readonly IReadOnlyDictionary<LiveMaintWord, (string One, string Many)> MaintWords = new Dictionary<LiveMaintWord, (string, string)>
        {
            [LiveMaintWord.Backup] = ("Backup", "backups"),
            [LiveMaintWord.LogBackup] = ("Log backup", "log backups"),
            [LiveMaintWord.Dbcc] = ("DBCC", "DBCC commands"),
            [LiveMaintWord.IndexMaintenance] = ("Index maintenance", "index maintenance commands"),
            [LiveMaintWord.IndexBuild] = ("Index build", "index builds"),
        };

        /// <summary>The muted line's heads (C3).</summary>
        internal const string CouldNotCheck = "Could not check: ";
        /// <inheritdoc cref="CouldNotCheck"/>
        internal const string NotReadYetText = "Checking memory and tempdb space.";

        /// <summary>
        /// THE strip (4.4, C1-H5, C3-H3): <paramref name="shown"/> is the page's Shown (per-tick chips), <paramref name="shownUtc"/>
        /// the page's TileShownUtc (every slow chip), through <see cref="LiveChipMath.For"/>.
        /// </summary>
        public static LiveChipStrip Build(LiveSample? shown, IReadOnlyList<LiveSample> ring, DateTime? shownUtc, LiveChipRules chipRules, LiveTileRules tileRules)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            var set = LiveChipMath.For(shown, ring, shownUtc, chipRules ?? LiveChipRules.None, tileRules ?? LiveTileRules.None);
            if (set.Chips.Count == 0 && set.Gaps.Count == 0) return LiveChipStrip.Empty;
            var chips = set.Chips
                .OrderBy(c => IndexOf(c.Kind)).ThenByDescending(c => c.Level).ThenBy(c => c.Word ?? 0)
                .Select((c, i) => View(c, shown, i)).ToList();
            return new LiveChipStrip(chips, Notes(set.Gaps));
        }

        /// <summary>THE class of a level (C3-M6: every LiveTileLevel maps here; Warning and Critical have a rule in SessionsTimeline.css).</summary>
        public static string LevelClass(LiveTileLevel level) => "live-chip-" + LiveTileLayout.LevelClass(level);

        /// <summary>
        /// THE level word a screen reader says before a chip's text (the colour is the eye's only cue): every coloured
        /// LiveTileLevel has one; None has none (no chip is drawn at None).
        /// </summary>
        internal static string LevelWord(LiveTileLevel level) => level switch
        {
            LiveTileLevel.Critical => "critical",
            LiveTileLevel.Warning => "warning",
            _ => "",
        };

        private static int IndexOf(LiveChipKind k)
        {
            for (int i = 0; i < Order.Count; i++) if (Order[i] == k) return i;
            return Order.Count;
        }

        private static string N(int v) => v.ToString("N0", Inv);

        private static LiveChipView View(LiveChip c, LiveSample? shown, int index)
        {
            int rowIndex = -1;
            if (c.Session != null && shown != null)
                for (int i = 0; i < shown.Rows.Count; i++) if (ReferenceEquals(shown.Rows[i], c.Session)) { rowIndex = i; break; }
            bool clickable = c.Kind is LiveChipKind.Idle or LiveChipKind.Maint && rowIndex >= 0;
            string key = "chip-" + ((int)c.Kind).ToString(Inv) + "-" + index.ToString(Inv);
            string word = LevelWord(c.Level);
            return new LiveChipView(c.Kind, "live-chip " + LevelClass(c.Level), Text(c), clickable, key, rowIndex, c.Session?.Session.SessionId ?? 0,
                word.Length == 0 ? "" : word + ": ");
        }

        /// <summary>The words of one chip (section 1's texts; C1-M6; C2-M2; C3-M5). Never a database name (SG1).</summary>
        internal static string Text(LiveChip c)
        {
            switch (c.Kind)
            {
                case LiveChipKind.Cpu:
                    return "Server CPU " + N(c.MachinePercent ?? 0) + "%: SQL Server " + N(c.SqlPercent ?? 0) + "%, everything else " + N(c.OtherPercent ?? 0) + "%";
                case LiveChipKind.Idle:
                {
                    var r = c.Session!;
                    string who = "SPID " + r.Session.SessionId.ToString(Inv) + (string.IsNullOrEmpty(r.Session.ProgramName) ? "" : " (" + r.Session.ProgramName + ")");
                    string tran = c.TranAgeSeconds is { } t ? "transaction open " + SessionTriageOrder.FormatAge(t) : "transaction age not reported";   // row I4
                    string blocks = r.ChainCount > 0 ? ", blocks " + BlockingChainCount.Sessions(r.ChainCount, r.DirectCount) : "";   // row I6
                    string one = who + " idle " + SessionTriageOrder.FormatAge(c.AgeSeconds) + ", " + tran + blocks;
                    return c.Count <= 1 ? one : N(c.Count) + " sessions idle with a transaction open; longest idle " + one;   // row I7
                }
                case LiveChipKind.MemGrant:
                    return N(c.Count) + (c.Count == 1 ? " query" : " queries") + " waiting for a memory grant, longest "
                        + SessionTriageOrder.FormatAge((c.WaitMs ?? 0) / 1000);
                case LiveChipKind.MemPressure:
                {
                    var parts = new List<string>();
                    if (c.LowSignal) parts.Add((c.IsLinux ? "the operating system" : "Windows") + " reports low physical memory");   // row G4L
                    if (c.ProcessLow) parts.Add("SQL Server reports low physical memory");
                    return "Memory pressure: " + string.Join("; ", parts);
                }
                case LiveChipKind.Tempdb:
                    return "tempdb is " + (c.Value ?? 0).ToString("0.#", Inv) + "% full";
                case LiveChipKind.Ag:
                    return "AG behind: " + c.Name + ", " + (c.Value is { } mb ? mb.ToString("N0", Inv) + " MB" : "an amount not reported") + " to send and redo";
                case LiveChipKind.Maint:
                {
                    var (one, many) = MaintWords[c.Word!.Value];
                    string pct = c.Percent is { } p ? N(p) + "%, " : "";
                    string age = (c.AgeAtLeast ? "at least " : "") + SessionTriageOrder.FormatAge(c.AgeSeconds);   // SG3, row M10c
                    string tail = pct + age + " (SPID " + (c.Session?.Session.SessionId ?? 0).ToString(Inv) + ")";
                    return c.Count <= 1 ? one + " running: " + tail : N(c.Count) + " " + many + " running; longest " + tail;   // rows M1, M8
                }
                default:
                    return "Unknown chip.";
            }
        }

        /// <summary>The reason a read gave (C2-M1): error 300 is the permission, any other number is said as it is.</summary>
        private static string Reason(int? error) => error == 300 ? "(needs VIEW SERVER STATE)" : "(error " + (error ?? 0).ToString(Inv) + ")";

        /// <summary>The words of one "could not check" entry, or null when the source is not a could-not-check (C3).</summary>
        internal static string? GapText(LiveChipGap g) => g.Source switch
        {
            LiveChipGapSource.OtherSessions => "other sessions (this login sees only its own)",
            LiveChipGapSource.IdleAgeUnknown => "how long " + N(g.Count) + (g.Count == 1 ? " session holding a transaction has" : " sessions holding a transaction have") + " been idle (not reported)",
            LiveChipGapSource.MemoryPressure => "memory pressure " + Reason(g.Error),
            LiveChipGapSource.TempdbSpace => g.Error == null ? "tempdb space (no size reported)" : "tempdb space " + Reason(g.Error),
            LiveChipGapSource.Ag => "availability groups " + Reason(g.Error),
            _ => null,
        };

        /// <summary>The muted line (C3): one "Could not check" sentence, then each turned-off alert, the rules, "not read yet".</summary>
        internal static IReadOnlyList<string> Notes(IReadOnlyList<LiveChipGap> gaps)
        {
            var notes = new List<string>();
            var could = gaps.OrderBy(g => g.Source).Select(GapText).Where(t => t != null).Select(t => t!).ToList();   // C3-M1's order: other sessions, memory, tempdb
            if (could.Count > 0) notes.Add(CouldNotCheck + string.Join("; ", could) + ".");
            foreach (var g in gaps.Where(g => g.Source == LiveChipGapSource.AlertOff)) notes.Add("Not checked: " + g.Name + " is turned off.");   // row T1
            if (gaps.Any(g => g.Source == LiveChipGapSource.ThresholdsNotLoaded)) notes.Add(LiveTileLayout.ThresholdsNotLoaded);   // row T3
            if (gaps.Any(g => g.Source == LiveChipGapSource.NotReadYet)) notes.Add(NotReadYetText);   // rows S7, S8
            return notes;
        }
    }
}
