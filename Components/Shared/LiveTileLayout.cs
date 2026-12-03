/* In the name of God, the Merciful, the Compassionate */

// Lane live-timeline-tiles (step 4a of the Live Sessions timeline, 2026-11-25; meta
// evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md, sections 4.3 and 4.4 with its three critic
// rulings and the small-build rulings, which win). The tile strip's layout: the ring in, strings and classes out.
//
// INVARIANTS (each with its guard by real name; tests: LiveTileLayoutTests):
//  V1  pure and MEMORY ONLY: the ring and the page's alert rules in, the strip out; no service, no SQL, no clock. A cursor move
//      re-runs Build over the ring (LiveCursorTests.U1_X8_the_cursor_and_the_pages_handlers_reach_no_server_batch walks the
//      page's handlers).
//  C3-H2 ONE resolver for every page state: the strip reads the sample LiveTileMath.At gives for the time on show, never the
//      sample on show itself (4 samples in 5 carry no Tiles at the 2 s dial).
//  D5/C3-H3 every colour decision calls AlertEvaluationService.IsThresholdBreached with the alert's own operator (critical
//      first, then warning, as the evaluator does); no comparison against a threshold is written here. Thresholds come from
//      the alerts the page passes (LiveTileRules.From over AlertDefinitionService.GetAlert), never from a constant.
//  V2/V3 a failed or refused read says so (StatusText, one text per (read, status) cell, PR-V2-all); an interval with no
//      reads says "no reads", never 0 ms; a NULL lag says "not reported", never 0.
//  SR-o (fix 2) an interval with no drive, no unmapped file and a database skipped says "Could not read drives.", never the
//      zero-rows text (LiveTileLayoutTests.SR_o_every_database_call_failed_says_could_not_read_drives_never_no_drive_holds_a_file).
//  D3b (fix 2) a drive interval that counted no file says "not counted this interval" in its four measures, never 0, and
//      gives the sparkline no point (LiveTileLayoutTests.D3b_a_drive_interval_that_counted_no_file_says_not_counted_and_gives_the_sparkline_no_point).
//  A11 only a replica LiveTileMath marked MayColour (a remote replica seen from the primary) is coloured.
//  X7  every string is invariant culture; the returned records hold only strings, ints, bools, enums and lists of them
//      (LiveLaneGeometryTests.X7_*, whose LayoutTypes list holds this type).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>Step 4a: one alert's effective rule as the page read it (AlertDefinitionService.GetAlert; user edits included).</summary>
    public sealed record LiveTileAlert(string Id, string Name, bool Enabled, double? Warning, double? Critical, string Operator);

    /// <summary>
    /// in (the tiles inject nothing). A null alert is missing from the catalogue; <see cref="Loaded"/> false: the store is
    /// damaged or an alert is missing (row T3). <see cref="LearnedLimits"/>: the evaluator may use learned limits for these
    /// alerts (UserSettingsService.GetAlertBaselineEnabled, or an alert's own deviation basis), which the tiles do not apply.
    /// </summary>
    public sealed record LiveTileRules(bool Loaded, bool LearnedLimits, LiveTileAlert? LatencyRead, LiveTileAlert? LatencyWrite,
        LiveTileAlert? SpaceLow, LiveTileAlert? AgSyncBehind, LiveTileAlert? AgRedoQueue)
    {
        public static readonly IReadOnlyList<string> AlertIds = new[] { "disk_latency_read", "disk_latency_write", "disk_space_low", "ag_sync_behind", "ag_redo_queue" };

        /// <summary>No alerts loaded (row T3's shape).</summary>
        public static readonly LiveTileRules None = new(false, false, null, null, null, null, null);

        /// <summary>
        /// The rules from the alert store: <paramref name="get"/> is AlertDefinitionService.GetAlert (side-effect free: a lock
        /// and a lookup), <paramref name="storeDamaged"/> its IsStoreDamaged, <paramref name="baselineOn"/>
        /// UserSettingsService.GetAlertBaselineEnabled (the evaluator's own gate).
        /// </summary>
        public static LiveTileRules From(Func<string, AlertDefinition?> get, bool storeDamaged, bool baselineOn)
        {
            if (get == null) throw new ArgumentNullException(nameof(get));
            if (storeDamaged) return None with { LearnedLimits = baselineOn };
            var defs = AlertIds.Select(get).ToArray();
            LiveTileAlert? Of(AlertDefinition? a) => a == null ? null
                : new LiveTileAlert(a.Id, a.Name, a.Enabled, a.Thresholds?.Warning, a.Thresholds?.Critical, a.Operator);
            bool deviation = defs.Any(a => a != null && a.BaselineDeviationPercent > 0 && !string.IsNullOrEmpty(a.BaselineQueryId));
            return new LiveTileRules(defs.All(a => a != null), baselineOn || deviation, Of(defs[0]), Of(defs[1]), Of(defs[2]), Of(defs[3]), Of(defs[4]));
        }
    }

    /// <summary>Step 4a: which of the three tile reads a status text is about.</summary>
    public enum LiveTileRead : byte { Drives, DriveMap, Ag }

    /// <summary>Step 4a (D5): a measure's colour: none, or the alert's warning or critical threshold crossed.</summary>
    public enum LiveTileLevel : byte { None, Warning, Critical }

    /// <summary>Step 4a: the whole strip for the time on show.</summary>
    public sealed record LiveTileStrip(string AsOf, IReadOnlyList<string> Notes, IReadOnlyList<LiveDriveTile> Drives,
        IReadOnlyList<LiveAgTile> Replicas, IReadOnlyList<string> Footnotes);

    /// <summary>
    /// Step 4a: one drive tile. <see cref="TileClass"/> carries the latency colour (D4, D5); <see cref="FreeClass"/> the
    /// free-space bar's (grey until disk_space_low's thresholds); <see cref="FreeWidth"/> the bar's width in its 0 to 100 box.
    /// </summary>
    public sealed record LiveDriveTile(string Title, string Roles, string TileClass, string LevelText, string Free, bool FreeRead,
        string FreeWidth, string FreeClass, string ReadRate, string WriteRate, string ReadLatency, string WriteLatency, string Worst,
        string Counted, LiveTileSpark Spark);

    /// <summary>Step 4a: one AG replica tile (A3 to A11).</summary>
    public sealed record LiveAgTile(string Title, string Kind, string RoleState, string TileClass, string LevelText, string SendQueue,
        string SendRate, string RedoQueue, string RedoRate, string Lag, string Note, LiveTileSpark Spark);

    /// <summary>Step 4a: a tile's two sparklines on the lanes' clock (<see cref="LiveTimeAxis"/>) and the cursor's dots.</summary>
    public sealed record LiveTileSpark(string ViewBox, string Top, IReadOnlyList<LiveTileLine> Lines, IReadOnlyList<LiveTileLine> Dots,
        string FirstLabel, string SecondLabel);

    /// <summary>Step 4a: one polyline (a run of points, or a dot drawn as a zero-length line with a round cap) and its class.</summary>
    public sealed record LiveTileLine(string Class, string Points);

    public static class LiveTileLayout
    {
        /// <summary>The sparkline's drawing size in SVG user units (stretched to the tile's width, as the lanes are).</summary>
        public const int SparkWidth = 200;
        /// <inheritdoc cref="SparkWidth"/>
        public const int SparkHeight = 40;

        public const string DrivesNotReadYet = "Drives: not read yet.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string DrivesZeroRows = "Drives read: no drive holds a database file.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string DriveMapNotReadYet = "Drive map: not read yet.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string DriveMapZeroRows = "Drive map read: no database file of an online database was found.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string DriveMapNotPermitted = "The drive split needs VIEW ANY DEFINITION: all database files are shown as one.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string AgNotReadYet = "Availability groups: not read yet.";
        /// <inheritdoc cref="DrivesNotReadYet"/>
        public const string AgNotPermitted = "AG names need VIEW ANY DEFINITION: availability groups are not shown.";
        /// <summary>D1, D10, D17: the io read gave no interval.</summary>
        public const string DrivesRestarted = "Drive counters restarted (a gap, a clock step or a server restart): the next reading shows them.";
        /// <summary>Row T3.</summary>
        public const string ThresholdsNotLoaded = "Alert thresholds not loaded: nothing is coloured.";
        /// <summary>A5: the tile of this server's own replica when it is a secondary.</summary>
        public const string SeenFromSecondary = "Seen from this secondary: only this replica.";
        /// <summary>A4, A6: a value SQL Server did not report.</summary>
        public const string NotReported = "not reported";
        /// <summary>D3b (fix 2): a drive interval in which every file restarted (FilesCounted 0) measured nothing; never 0.</summary>
        public const string ReadRateNotCounted = "read rate not counted this interval";
        /// <inheritdoc cref="ReadRateNotCounted"/>
        public const string WriteRateNotCounted = "write rate not counted this interval";
        /// <inheritdoc cref="ReadRateNotCounted"/>
        public const string ReadLatencyNotCounted = "read latency not counted this interval";
        /// <inheritdoc cref="ReadRateNotCounted"/>
        public const string WriteLatencyNotCounted = "write latency not counted this interval";

        /// <summary>The strip's footnotes (L5, SR1, M7, C2-M4, C2-M5, C3-M4).</summary>
        public const string NoteDrivesOnly = "Only drives that hold database files are shown; backup writes are not in file activity.";
        /// <inheritdoc cref="NoteDrivesOnly"/>
        public const string NoteInternal = "SQL Server's internal databases are not shown.";
        /// <inheritdoc cref="NoteDrivesOnly"/>
        public const string NoteWorstFile = "Latency colours come from the worst file with at least 4 operations a second, as the disk latency alerts do; the numbers are the drive's totals.";
        /// <inheritdoc cref="NoteDrivesOnly"/>
        public const string NotePrimaryOnly = "Queues are coloured from the primary only, as the AG alerts read remote replicas.";
        /// <inheritdoc cref="NoteDrivesOnly"/>
        public const string NoteLag = "Seconds behind is not coloured; the data-loss alert measures hardening age.";
        /// <inheritdoc cref="NoteDrivesOnly"/>
        public const string NoteLearned = "Coloured by the fixed thresholds; learned limits are not applied here.";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private const double Mb = 1048576.0;

        /// <summary>
        /// V2 (C2-M7, C3-M2): THE status text of one read: <paramref name="zeroRows"/> only with Read. Read with rows, AG Off
        /// (A1) and AG zero rows (A2) give "" (draws nothing). <paramref name="error"/> is the error number (S9: no text).
        /// </summary>
        public static string StatusText(LiveTileRead read, LiveTileReadStatus status, bool zeroRows, int? error)
        {
            string err = error is { } e ? " (error " + e.ToString(Inv) + (e is 229 or 297 or 300 ? ", permission" : "") + ")" : "";
            return (read, status) switch
            {
                (LiveTileRead.Drives, LiveTileReadStatus.NotAsked) => DrivesNotReadYet,
                (LiveTileRead.Drives, LiveTileReadStatus.Read) => zeroRows ? DrivesZeroRows : "",
                (LiveTileRead.Drives, LiveTileReadStatus.Failed) => "Could not read drives" + err + ".",
                (LiveTileRead.Drives, LiveTileReadStatus.Off) => "Drives: unexpected status 3.",
                (LiveTileRead.Drives, LiveTileReadStatus.NotPermitted) => "Drives: unexpected status 4.",
                (LiveTileRead.DriveMap, LiveTileReadStatus.NotAsked) => DriveMapNotReadYet,
                (LiveTileRead.DriveMap, LiveTileReadStatus.Read) => zeroRows ? DriveMapZeroRows : "",
                (LiveTileRead.DriveMap, LiveTileReadStatus.Failed) => "Could not read which drive holds each file" + err + ": free space is not read.",
                (LiveTileRead.DriveMap, LiveTileReadStatus.Off) => "Drive map: unexpected status 3.",
                (LiveTileRead.DriveMap, LiveTileReadStatus.NotPermitted) => DriveMapNotPermitted,
                (LiveTileRead.Ag, LiveTileReadStatus.NotAsked) => AgNotReadYet,
                (LiveTileRead.Ag, LiveTileReadStatus.Read) => "",
                (LiveTileRead.Ag, LiveTileReadStatus.Failed) => "Could not read availability groups" + err + ".",
                (LiveTileRead.Ag, LiveTileReadStatus.Off) => "",
                (LiveTileRead.Ag, LiveTileReadStatus.NotPermitted) => AgNotPermitted,
                _ => "Unknown read status.",
            };
        }

        /// <summary>
        /// D5, C3-H3: THE colour of one value under one alert: none when the alert is missing or off, or there is no value
        /// (D22); else critical, then warning, each through AlertEvaluationService.IsThresholdBreached with the alert's operator.
        /// </summary>
        public static LiveTileLevel Level(double? value, LiveTileAlert? alert)
        {
            if (alert == null || !alert.Enabled || value is not { } v) return LiveTileLevel.None;
            if (AlertEvaluationService.IsThresholdBreached(v, alert.Critical, alert.Operator)) return LiveTileLevel.Critical;
            if (AlertEvaluationService.IsThresholdBreached(v, alert.Warning, alert.Operator)) return LiveTileLevel.Warning;
            return LiveTileLevel.None;
        }

        /// <summary>The CSS class suffix and the words of a level (the words keep it readable without colour).</summary>
        public static string LevelClass(LiveTileLevel level) => level switch
        {
            LiveTileLevel.Critical => "critical",
            LiveTileLevel.Warning => "warning",
            _ => "ok",
        };

        /// <summary>
        /// THE strip for the time on show (<paramref name="shownUtc"/>: the pinned sample's server time, or the newest Data
        /// sample's when Live, PS2 to PS4), over the ring the lanes draw. Resolves through LiveTileMath.At (C3-H2): none at or
        /// before it gives "not read yet" (PS5); a reading older than three io periods is drawn with its age (PS6).
        /// </summary>
        public static LiveTileStrip Build(IReadOnlyList<LiveSample> ring, DateTime? shownUtc, LiveTileRules rules)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            rules ??= LiveTileRules.None;
            var (sample, age) = LiveTileMath.At(ring, shownUtc);
            var notes = new List<string>();
            var foot = new List<string> { NoteDrivesOnly, NoteInternal, NoteWorstFile };
            if (!rules.Loaded) notes.Add(ThresholdsNotLoaded);
            foreach (var a in new[] { rules.LatencyRead, rules.LatencyWrite, rules.SpaceLow, rules.AgSyncBehind, rules.AgRedoQueue })
                if (a != null && !a.Enabled) notes.Add(a.Name + " is off: its measure is not coloured.");
            if (rules.LearnedLimits) foot.Add(NoteLearned);
            if (sample?.Tiles is not { } t)
            {
                notes.Insert(0, DrivesNotReadYet);
                return new LiveTileStrip("", notes, Array.Empty<LiveDriveTile>(), Array.Empty<LiveAgTile>(), foot);
            }

            int period = t.IoEverySeconds + Math.Max(1, sample.TickSeconds);   // SB4: the real period is the cadence plus one tick
            string asOf = "As of " + (sample.ServerLocal?.ToString("HH':'mm':'ss", Inv) ?? "?") + " server time";
            if (age is { } old && old.TotalSeconds > 3.0 * period) asOf += " (" + ((long)old.TotalSeconds).ToString("N0", Inv) + " s old)";

            var statusNotes = new List<string>();
            void Add(string s) { if (s.Length > 0) statusNotes.Add(s); }
            if (t.IoStatus != LiveTileReadStatus.Read) Add(StatusText(LiveTileRead.Drives, t.IoStatus, false, t.IoError));
            else if (t.Interval == LiveTileInterval.FirstRead) Add(DrivesNotReadYet);
            else if (t.Interval == LiveTileInterval.Restarted) Add(DrivesRestarted);
            else if (t.Drives.Count == 0 && t.FilesUnmapped == 0 && t.FilesNoVolume == 0)   // SR-o: every database's call failed is not "no drive"
                Add(t.DbsSkipped > 0 ? StatusText(LiveTileRead.Drives, LiveTileReadStatus.Failed, false, null) : StatusText(LiveTileRead.Drives, LiveTileReadStatus.Read, true, null));
            Add(t.VolStatus == LiveTileReadStatus.Read ? StatusText(LiveTileRead.DriveMap, t.VolStatus, t.FoldersTotal == 0, null)
                : StatusText(LiveTileRead.DriveMap, t.VolStatus, false, t.VolError));
            if (t.VolStatus == LiveTileReadStatus.Failed && t.Drives.Any(d => d.AllFiles)) Add("All database files are shown as one.");   // D16b
            if (t.FoldersMapped < t.FoldersTotal) Add("Drives mapped in turn: " + t.FoldersMapped.ToString("N0", Inv) + " of " + t.FoldersTotal.ToString("N0", Inv) + " folders.");   // D21
            if (t.FilesUnmapped > 0) Add(Count(t.FilesUnmapped, "file is", "files are") + " not on a mapped drive yet.");   // D6
            if (t.FilesNoVolume > 0) Add(Count(t.FilesNoVolume, "file's", "files'") + " drive could not be read.");          // D7
            if (t.DbsSkipped > 0) Add(Count(t.DbsSkipped, "database", "databases") + " could not be read.");                 // SR-f
            if (t.IoEverySeconds > (int)LiveTileMath.IoReadEveryMin.TotalSeconds) Add("Drives read every " + period.ToString("N0", Inv) + " s.");   // SR2, SB4
            Add(t.AgStatus == LiveTileReadStatus.Read ? StatusText(LiveTileRead.Ag, t.AgStatus, t.Replicas.Count == 0, null)
                : StatusText(LiveTileRead.Ag, t.AgStatus, false, t.AgError));
            notes.InsertRange(0, statusNotes);

            var newest = ring.LastOrDefault(s => s.ServerUtc != null)?.ServerUtc ?? sample.ServerUtc!.Value;
            var start = LiveTimeAxis.Start(newest);
            var history = ring.Where(s => s.Tiles != null && s.ServerUtc is { } u && u >= start && u <= newest).ToList();

            var drives = t.Drives.Select(d => Drive(d, sample, history, start, rules)).ToList();
            var replicas = t.Replicas.Where(r => r.Drawn).Select(r => Replica(r, sample, history, start, rules)).ToList();
            if (replicas.Count > 0) { foot.Add(NotePrimaryOnly); foot.Add(NoteLag); }
            return new LiveTileStrip(asOf, notes, drives, replicas, foot);
        }

        private static string Count(int n, string one, string many) => n.ToString("N0", Inv) + " " + (n == 1 ? one : many);

        private static string F1(double v) => v.ToString("0.0", Inv);

        private static string Rate(long bytes, double seconds) => seconds > 0 ? F1(bytes / seconds / Mb) : "0.0";

        private static string Size(long bytes) => bytes >= 1024L * 1024 * 1024 * 1024
            ? (bytes / (1024.0 * 1024 * 1024 * 1024)).ToString("0.0", Inv) + " TB" : (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", Inv) + " GB";

        private static LiveTileLevel Worse(LiveTileLevel a, LiveTileLevel b) => a > b ? a : b;

        private static LiveDriveTile Drive(LiveDriveInterval d, LiveSample shown, List<LiveSample> history, DateTime start, LiveTileRules rules)
        {
            string title = d.AllFiles ? "All database files"
                : (d.MountPoint ?? d.VolumeKey) + (string.IsNullOrEmpty(d.VolumeName) ? "" : " (" + d.VolumeName + ")");
            var roles = new List<string>();
            if (d.Roles.HasFlag(LiveDriveRoles.Data)) roles.Add("data");
            if (d.Roles.HasFlag(LiveDriveRoles.Logs)) roles.Add("logs");
            if (d.Roles.HasFlag(LiveDriveRoles.Tempdb)) roles.Add("tempdb");
            if (d.Roles.HasFlag(LiveDriveRoles.Other)) roles.Add("other");

            // D5, M7, C2-M5: the colour from the worst file over the alerts' minimum (null: no file reached it, D22).
            var readLevel = Level(d.WorstReadMs, rules.LatencyRead);
            var writeLevel = Level(d.WorstWriteMs, rules.LatencyWrite);
            var level = Worse(readLevel, writeLevel);
            var worst = new List<string>();
            if (readLevel != LiveTileLevel.None) worst.Add("worst file " + F1(d.WorstReadMs!.Value) + " ms per read");
            if (writeLevel != LiveTileLevel.None) worst.Add("worst file " + F1(d.WorstWriteMs!.Value) + " ms per write");

            bool freeRead = !d.AllFiles && d.TotalBytes is > 0 && d.AvailableBytes is { };
            string free = "free space not read", width = "0", freeClass = "live-tile-free-ok";
            if (freeRead)
            {
                long total = d.TotalBytes!.Value, avail = d.AvailableBytes!.Value;
                free = Size(avail) + " free of " + Size(total);
                width = Math.Clamp((int)Math.Round(100.0 * avail / total), 0, 100).ToString(Inv);
                freeClass = "live-tile-free-" + LevelClass(Level(avail / 1048576, rules.SpaceLow));   // the alert's own integer MB
            }

            string counted = d.FilesCounted.ToString("N0", Inv) + (d.FilesCounted == 1 ? " file" : " files")
                + (d.FilesSkipped > 0 ? "; " + Count(d.FilesSkipped, "file", "files") + " restarted (not counted)" : "")
                + " over " + F1(d.Seconds) + " s";
            bool notCounted = d.FilesCounted == 0;   // D3b: every file restarted in this interval (a restart inside the gap rule, an offline/online)

            var spark = Spark(history, shown, start, s => s.Tiles!.Interval == LiveTileInterval.Interval
                    ? s.Tiles.Drives.FirstOrDefault(y => y.VolumeKey == d.VolumeKey && y.AllFiles == d.AllFiles) is { Seconds: > 0, FilesCounted: > 0 } iv   // D3b: counted nothing, no point
                        ? (iv.BytesRead / iv.Seconds / Mb, iv.BytesWritten / iv.Seconds / Mb) : null
                    : null,
                " MB/s", "read", "written");
            return new LiveDriveTile(title, roles.Count == 0 ? "no files counted" : string.Join(", ", roles), "live-tile live-tile-" + LevelClass(level),
                level == LiveTileLevel.None ? "" : "latency " + LevelClass(level), free, freeRead, width, freeClass,
                notCounted ? ReadRateNotCounted : Rate(d.BytesRead, d.Seconds) + " MB/s read", notCounted ? WriteRateNotCounted : Rate(d.BytesWritten, d.Seconds) + " MB/s written",
                notCounted ? ReadLatencyNotCounted : d.Reads > 0 ? F1((double)d.StallReadMs / d.Reads) + " ms per read" : "no reads",
                notCounted ? WriteLatencyNotCounted : d.Writes > 0 ? F1((double)d.StallWriteMs / d.Writes) + " ms per write" : "0 writes",
                string.Join("; ", worst), counted, spark);
        }

        private static string Mbs(long? kb, string unit) => kb is { } v ? F1(v / 1024.0) + unit : NotReported;

        private static LiveAgTile Replica(LiveAgReplica r, LiveSample shown, List<LiveSample> history, DateTime start, LiveTileRules rules)
        {
            // A11, C2-M5: only a remote replica seen from the primary is coloured; MB = KB / 1024 in whole numbers, as both alerts compute it.
            var level = r.MayColour
                ? Worse(Level(r.MaxDbSendRedoKb is { } sr ? sr / 1024 : null, rules.AgSyncBehind), Level(r.MaxDbRedoKb is { } rd ? rd / 1024 : null, rules.AgRedoQueue))
                : LiveTileLevel.None;
            var role = new List<string>();
            if (r.IsLocal == true) role.Add("this server");
            role.Add(r.Role ?? "role not reported");
            role.Add(r.ConnectedState ?? "state not reported");
            if (r.SyncHealth != null) role.Add(r.SyncHealth);
            if (r.Databases is { } n) role.Add(Count(n, "database", "databases"));
            var spark = Spark(history, shown, start, s => s.Tiles!.Replicas.FirstOrDefault(y => y.Drawn && y.AgName == r.AgName && y.ReplicaName == r.ReplicaName) is { } rp
                    && rp.SendQueueKb is { } sq && rp.RedoQueueKb is { } rq ? (sq / 1024.0, rq / 1024.0) : null,
                " MB", "send queue", "redo queue");
            return new LiveAgTile(r.AgName + " / " + r.ReplicaName, r.IsDistributed ? "distributed AG" : "", string.Join(", ", role),
                "live-tile live-tile-" + LevelClass(level), level == LiveTileLevel.None ? "" : "queue " + LevelClass(level),
                "send queue " + Mbs(r.SendQueueKb, " MB"), "send rate " + Mbs(r.SendRateKbs, " MB/s"),
                "redo queue " + Mbs(r.RedoQueueKb, " MB"), "redo rate " + Mbs(r.RedoRateKbs, " MB/s"),
                r.LagSeconds is { } lag ? lag.ToString("N0", Inv) + " s behind" : "seconds behind " + NotReported,
                r.SeenFromSecondary ? SeenFromSecondary : "", spark);
        }

        /// <summary>
        /// Two sparklines over the samples that carry Tiles (one point per io read, straight segments), on the lanes' clock;
        /// a break where a sample has no value or the next point is more than three io periods later (D10); the cursor's dots
        /// at the sample on show.
        /// </summary>
        private static LiveTileSpark Spark(List<LiveSample> history, LiveSample shown, DateTime start, Func<LiveSample, (double A, double B)?> value,
            string unit, string first, string second)
        {
            var points = history.Select(s => (S: s, V: value(s))).ToList();
            double top = Math.Max(0.1, points.Where(p => p.V != null).Select(p => Math.Max(p.V!.Value.A, p.V.Value.B)).DefaultIfEmpty(0).Max());
            string X(LiveSample s) => LiveTimeAxis.X(s.ServerUtc!.Value, start, SparkWidth).ToString("0.##", Inv);
            string Y(double v) => (SparkHeight - SparkHeight * Math.Min(v, top) / top).ToString("0.##", Inv);
            var lines = new List<LiveTileLine>();
            foreach (var (which, cls) in new[] { (0, "live-tile-spark-a"), (1, "live-tile-spark-b") })
            {
                var run = new List<string>();
                LiveSample? prev = null;
                void Flush() { if (run.Count > 0) lines.Add(new LiveTileLine(cls, string.Join(" ", run.Count == 1 ? new[] { run[0], run[0] } : run.ToArray()))); run.Clear(); }
                foreach (var (s, v) in points)
                {
                    if (v is not { } pair) { Flush(); prev = null; continue; }
                    if (prev != null && (s.ServerUtc!.Value - prev.ServerUtc!.Value).TotalSeconds > 3.0 * (s.Tiles!.IoEverySeconds + Math.Max(1, s.TickSeconds))) Flush();
                    run.Add(X(s) + " " + Y(which == 0 ? pair.A : pair.B));
                    prev = s;
                }
                Flush();
            }
            var dots = new List<LiveTileLine>();
            if (points.FirstOrDefault(p => ReferenceEquals(p.S, shown)).V is { } at)
            {
                dots.Add(new LiveTileLine("live-tile-dot-a", X(shown) + " " + Y(at.A) + " " + X(shown) + " " + Y(at.A)));
                dots.Add(new LiveTileLine("live-tile-dot-b", X(shown) + " " + Y(at.B) + " " + X(shown) + " " + Y(at.B)));
            }
            return new LiveTileSpark("0 0 " + SparkWidth.ToString(Inv) + " " + SparkHeight.ToString(Inv), "top " + F1(top) + unit, lines, dots, first, second);
        }
    }
}
