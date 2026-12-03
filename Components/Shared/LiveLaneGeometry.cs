/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// The live timeline's two lanes as plain shapes (lane live-sessions-timeline-lanes, step 2b, small build; meta
    /// evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md, sections 4.1 and 5, rows L1 to L10).
    /// Pure: the ring in, the shapes out; no service, no renderer, no mutable static field. <c>LiveLanes.razor</c> only
    /// draws what this returns.
    ///
    /// <para>INVARIANT U4: lanes draw straight segments between real samples. Nothing is smoothed, interpolated past a
    /// break, or drawn as 0 when it was not read. Two consecutive ring samples are joined only when <see cref="Joined"/>
    /// says so (row L4); otherwise both lanes break and the gap is a "not read" box. The window's left part that the ring
    /// does not reach is a "not kept" box (rows L1, L9), never 0.</para>
    ///
    /// <para>INVARIANT (critic rulings F6, S13, X7): every value this returns for an SVG attribute is a string already
    /// written with <see cref="CultureInfo.InvariantCulture"/>; the returned types hold only string, int, bool or enum
    /// properties, so the razor renders no double. Points are separated by spaces only (no comma), which SVG accepts.
    /// Pinned by LiveLaneGeometryTests (its reflection census over the returned types, and the de-DE test).</para>
    /// </summary>
    public static class LiveLaneGeometry
    {
        /// <summary>The drawing's width in SVG user units; the page scales it to the column.</summary>
        public const int PlotWidth = 1000;

        /// <summary>The height of each lane's plot in SVG user units.</summary>
        public const int LaneHeight = 120;

        public const int AxisHeight = 18;

        /// <summary>Row L4: two samples are joined when their spacing is at most this many times the larger tick.</summary>
        public const int BreakTickMultiple = 3;

        public const string MachineCpuRead = "Whole machine";
        /// <inheritdoc cref="MachineCpuRead"/>
        public const string MachineCpuNoReadingYet = "Whole machine: no reading yet";
        /// <inheritdoc cref="MachineCpuRead"/>
        public const string MachineCpuNotAvailable = "Whole machine: not available on this server";

        /// <summary>
        /// the next of these, then to the next hundred.
        /// </summary>
        public static IReadOnlyList<int> ScaleSteps => new[] { 4, 8, 12, 16, 20, 25, 30, 40, 50, 60, 80, 100 };

        /// <summary>V5 (rows L7, L13, L14): the scale top for a largest stack of <paramref name="largest"/>.</summary>
        public static int ScaleTop(int largest)
        {
            var v = Math.Max(4, largest);
            foreach (var step in ScaleSteps) if (v <= step) return step;
            return (v + 99) / 100 * 100;
        }

        /// <summary>The whole-machine line's points are joined when at most this far apart (the L4 rule at the ring's one-minute records).</summary>
        public static readonly TimeSpan MachineJoin = TimeSpan.FromMinutes(3);

        /// <summary>
        /// </summary>
        public static IReadOnlyList<LiveBand> LaneBands => new[]
        {
            LiveBand.OnCpu, LiveBand.WaitingForCpu, LiveBand.Disk, LiveBand.LogWrite,
            LiveBand.Other, LiveBand.Blocked, LiveBand.IdleInTransaction,
        };

        /// <summary>
        /// X11). The colour is set in wwwroot/css/SessionsTimeline.css from the theme's semantic custom properties.
        /// </summary>
        public static string BandClass(LiveBand band) => band switch
        {
            LiveBand.OnCpu => "live-band live-band-oncpu",
            LiveBand.WaitingForCpu => "live-band live-band-waitcpu",
            LiveBand.Disk => "live-band live-band-disk",
            LiveBand.LogWrite => "live-band live-band-logwrite",
            LiveBand.Other => "live-band live-band-other",
            LiveBand.Blocked => "live-band live-band-blocked",
            LiveBand.IdleInTransaction => "live-band live-band-idletran",
            LiveBand.IdleWait => "live-band live-band-idlewait",
            _ => "live-band live-band-other",
        };

        public static string BandLabel(LiveBand band) => band switch
        {
            LiveBand.OnCpu => "On CPU",
            LiveBand.WaitingForCpu => "Waiting for CPU",
            LiveBand.Disk => "Disk",
            LiveBand.LogWrite => "Log write",
            LiveBand.Blocked => "Blocked",
            LiveBand.IdleInTransaction => "Idle in transaction or holding locks",   // K-WORD: the band holds both
            LiveBand.IdleWait => "Idle wait",
            _ => "Other",
        };

        /// <summary>
        /// one constant, used by the lanes and by LiveSessionHistory's cells (a sample that dropped rows: "not kept").
        /// </summary>
        public const string NotKeptClass = "live-lane-notkept";

        /// <summary>The class of a break between runs of joined samples (row L4); step 3 (C3-M4): LiveSessionHistory's "gap" cell too.</summary>
        public const string NotReadClass = "live-lane-notread";

        /// <summary>
        /// Adrian's lane-axis request (step 3 brief, rows Y1 to Y7): the class of a lane's two faint grid lines, at the half and
        /// the top of its scale. Their values are the HTML y axis's labels (<see cref="LiveLaneYAxis"/>).
        /// </summary>
        public const string GridClass = "live-lane-grid";

        public const string WorkUnit = "sessions";

        /// <summary>
        /// Row L4 (and L5): two consecutive samples are joined only when the later one's server time minus the earlier
        /// one's is at most <see cref="BreakTickMultiple"/> times the larger of their ticks.
        /// </summary>
        public static bool Joined(LiveSample earlier, LiveSample later)
        {
            if (earlier == null) throw new ArgumentNullException(nameof(earlier));
            if (later == null) throw new ArgumentNullException(nameof(later));
            if (earlier.ServerUtc is not { } a || later.ServerUtc is not { } b) return false;
            var tick = Math.Max(earlier.TickSeconds, later.TickSeconds);
            var span = b - a;
            return span >= TimeSpan.Zero && span <= TimeSpan.FromSeconds((double)BreakTickMultiple * tick);
        }

        /// <summary>
        /// The two lanes for <paramref name="ring"/> (oldest first, Data samples only, as the sampler keeps it). Step 2b, 4.2:
        /// <paramref name="cursorUtc"/> (a pinned sample's ServerUtc; null = Live) draws a vertical cursor line in both lanes
        /// when it falls inside the window.
        /// </summary>
        public static LiveLanesShape Build(IReadOnlyList<LiveSample> ring, DateTime? cursorUtc = null,
            IReadOnlyList<LiveMarkIncident>? marks = null)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            var samples = ring.Where(s => s.Kind == LiveSampleKind.Data && s.ServerUtc != null).ToList();
            var bands = LaneBands;

            var workBox = $"0 0 {PlotWidth.ToString(CultureInfo.InvariantCulture)} {LaneHeight.ToString(CultureInfo.InvariantCulture)}";
            var cpuBox = $"0 0 {PlotWidth.ToString(CultureInfo.InvariantCulture)} {(LaneHeight + AxisHeight).ToString(CultureInfo.InvariantCulture)}";

            if (samples.Count == 0)
            {
                // Row L1: nothing was read; the whole window is "not kept", and no point is drawn.
                var all = new List<LiveLaneBox> { Box(0, PlotWidth, LaneHeight, NotKeptClass) };
                return new LiveLanesShape(
                    WithYAxis(new LiveLane(workBox, all, Array.Empty<LiveLaneBox>(), Array.Empty<LiveLanePolygon>(),
                        Array.Empty<LiveLanePolyline>(), Array.Empty<LiveLanePoint>(), null, ScaleTop(0).ToString(CultureInfo.InvariantCulture)), WorkYAxis(ScaleTop(0))),
                    WithYAxis(new LiveLane(cpuBox, all, Array.Empty<LiveLaneBox>(), Array.Empty<LiveLanePolygon>(),
                        Array.Empty<LiveLanePolyline>(), Array.Empty<LiveLanePoint>(), null, "100%"), CpuYAxis),
                    Array.Empty<LiveLaneTick>(), false, MachineCpuNoReadingYet);
            }

            var newest = samples[^1].ServerUtc!.Value;
            var start = LiveTimeAxis.Start(newest);   // C3-H4: the one window and x map
            samples = samples.Where(s => s.ServerUtc!.Value >= start).ToList();
            double X(DateTime t) => LiveTimeAxis.X(t, start, PlotWidth);

            // Runs of joined samples (row L4); a break between runs is a "not read" box in both lanes.
            var runs = new List<List<LiveSample>> { new() { samples[0] } };
            var notRead = new List<LiveLaneBox>();
            for (int i = 1; i < samples.Count; i++)
            {
                if (Joined(samples[i - 1], samples[i])) runs[^1].Add(samples[i]);
                else
                {
                    notRead.Add(Box(X(samples[i - 1].ServerUtc!.Value), X(samples[i].ServerUtc!.Value), LaneHeight, NotReadClass));
                    runs.Add(new List<LiveSample> { samples[i] });
                }
            }

            // Rows L1, L9: the window's left part the ring does not reach.
            var notKept = new List<LiveLaneBox>();
            var oldestX = X(samples[0].ServerUtc!.Value);
            if (oldestX > 0) notKept.Add(Box(0, oldestX, LaneHeight, NotKeptClass));

            int? cores = samples[^1].CpuCount;
            var largest = samples.Max(s => s.BandCounts.Working);
            var yMax = ScaleTop(largest);   // V5: from the stacks only; the core count matters only when work reaches it
            double YWork(int v) => LaneHeight - (double)LaneHeight * v / yMax;

            var areas = new List<LiveLanePolygon>();
            var workLines = new List<LiveLanePolyline>();
            var workPoints = new List<LiveLanePoint>();
            foreach (var run in runs)
            {
                if (run.Count == 1)
                {
                    // Row L2: one sample is a point, never a segment.
                    var s = run[0];
                    workPoints.Add(new LiveLanePoint(CssSvgNum.F(X(s.ServerUtc!.Value)), CssSvgNum.F(YWork(s.BandCounts.Working)), "live-lane-point"));
                    continue;
                }
                var lower = new int[run.Count];
                foreach (var band in bands)
                {
                    var upper = new int[run.Count];
                    for (int i = 0; i < run.Count; i++) upper[i] = lower[i] + CountOf(run[i].BandCounts, band);
                    var pts = new List<string>(run.Count * 2);
                    for (int i = 0; i < run.Count; i++) pts.Add(Pt(X(run[i].ServerUtc!.Value), YWork(upper[i])));
                    for (int i = run.Count - 1; i >= 0; i--) pts.Add(Pt(X(run[i].ServerUtc!.Value), YWork(lower[i])));
                    areas.Add(new LiveLanePolygon(string.Join(" ", pts), BandClass(band)));
                    lower = upper;
                }
                // The stack's top edge: drawn at 0 when every band was read as 0 (row L8: flat, not a break).
                workLines.Add(new LiveLanePolyline(
                    string.Join(" ", run.Select(s => Pt(X(s.ServerUtc!.Value), YWork(s.BandCounts.Working)))), "live-lane-total"));
            }
            LiveLaneLine? coreLine = cores is { } c && c > 0 && c <= yMax
                ? new LiveLaneLine(CssSvgNum.F(0), CssSvgNum.F(YWork(c)), CssSvgNum.F(PlotWidth), CssSvgNum.F(YWork(c)), "live-lane-cores")
                : null;
            var coreNote = cores is { } cn && cn > yMax ? $"cores: {cn.ToString(CultureInfo.InvariantCulture)} (above the scale)" : "";
            // Rows Y5, Y6: the core line's right-edge label, at the core count's fraction of the lane height (liveLanes.js
            // layoutYAxis sets style.bottom from it); none when the line is not drawn (above the scale, or no core count).
            var coreLabel = coreLine != null ? cores!.Value.ToString(CultureInfo.InvariantCulture) + " cores" : "";
            var coreFrac = coreLine != null ? ((double)cores!.Value / yMax).ToString("0.####", CultureInfo.InvariantCulture) : "0";
            var work = WithYAxis(new LiveLane(workBox, notKept, notRead, areas, workLines, workPoints, coreLine,
                yMax.ToString(CultureInfo.InvariantCulture)), WorkYAxis(yMax));

            static double Clamp(double p) => Math.Max(0, Math.Min(100, p));
            double YCpu(double p) => LaneHeight - LaneHeight * Clamp(p) / 100.0;
            var cpuAreas = new List<LiveLanePolygon>();
            var cpuLines = new List<LiveLanePolyline>();
            var cpuPoints = new List<LiveLanePoint>();
            foreach (var run in runs)
            {
                var piece = new List<LiveSample>();
                void Flush()
                {
                    if (piece.Count == 1)
                    {
                        var s = piece[0];
                        cpuPoints.Add(new LiveLanePoint(CssSvgNum.F(X(s.ServerUtc!.Value)), CssSvgNum.F(YCpu(s.SqlServerCpuPercent!.Value)), "live-cpu-point"));
                    }
                    else if (piece.Count > 1)
                    {
                        var top = piece.Select(s => Pt(X(s.ServerUtc!.Value), YCpu(s.SqlServerCpuPercent!.Value))).ToList();
                        cpuLines.Add(new LiveLanePolyline(string.Join(" ", top), "live-cpu-sql"));
                        var floor = new[]
                        {
                            Pt(X(piece[^1].ServerUtc!.Value), LaneHeight),
                            Pt(X(piece[0].ServerUtc!.Value), LaneHeight),
                        };
                        cpuAreas.Add(new LiveLanePolygon(string.Join(" ", top.Concat(floor)), "live-cpu-sql-area"));
                    }
                    piece = new List<LiveSample>();
                }
                foreach (var s in run)
                {
                    if (s.SqlServerCpuPercent is { } p && !double.IsNaN(p) && !double.IsInfinity(p)) piece.Add(s);
                    else Flush();
                }
                Flush();
            }
            // 4.5 (row L10): the whole machine per minute, 100 less idle, from the ring records the samples carry.
            var machine = new SortedDictionary<DateTime, int>();
            foreach (var s in samples)
                if (s.MachineCpu != null)
                    foreach (var rec in s.MachineCpu)
                        if (rec.IdlePercent is { } idle && rec.ServerUtc >= start && rec.ServerUtc <= newest) machine[rec.ServerUtc] = 100 - idle;
            var mPiece = new List<KeyValuePair<DateTime, int>>();
            void FlushMachine()
            {
                if (mPiece.Count == 1)
                    cpuPoints.Add(new LiveLanePoint(CssSvgNum.F(X(mPiece[0].Key)), CssSvgNum.F(YCpu(mPiece[0].Value)), "live-cpu-machine-point"));
                else if (mPiece.Count > 1)
                    cpuLines.Add(new LiveLanePolyline(string.Join(" ", mPiece.Select(p => Pt(X(p.Key), YCpu(p.Value)))), "live-cpu-machine"));
                mPiece = new List<KeyValuePair<DateTime, int>>();
            }
            foreach (var kv in machine)
            {
                if (mPiece.Count > 0 && kv.Key - mPiece[^1].Key > MachineJoin) FlushMachine();
                mPiece.Add(kv);
            }
            FlushMachine();
            var machineLegend = samples[^1].IsLinux ? MachineCpuNotAvailable
                : machine.Count > 0 ? MachineCpuRead
                : samples.Any(s => s.RingStatus == LiveReadStatus.Failed) ? MachineCpuNotAvailable
                : samples.Any(s => s.RingStatus == LiveReadStatus.Read) ? MachineCpuNotAvailable
                : MachineCpuNoReadingYet;

            var cpu = WithYAxis(new LiveLane(cpuBox, notKept, notRead, cpuAreas, cpuLines, cpuPoints, null, "100%"), CpuYAxis);

            // 4.3 (rows M1, M2): a mark per incident at its start, clamped into the window; marks closer than a mark's
            // width are moved apart so each stays clickable. Gate round 1 ruling R2 (rows M2b, M2c): two passes, forward
            // (x_i >= x_(i-1) + MarkWidth), then backward from the right (x_last <= PlotWidth - MarkWidth, x_i <= x_(i+1) -
            // MarkWidth), then each x clamped to >= 0. When the marks cannot all fit apart they keep their order, stay
            // inside and may overlap. Tests: LiveMarksTests.M2b_three_marks_at_the_right_edge_stay_inside_and_apart and
            // M2c_more_marks_than_fit_stay_inside_and_in_order.
            var placed = new List<LiveLaneMark>();
            if (marks != null)
            {
                var order = marks.Select((inc, idx) => (inc, idx)).OrderBy(p => p.inc.StartServerUtc).ToList();
                var xs = order.Select(p => Math.Max(0, Math.Min(PlotWidth - LiveMarks.MarkWidth, X(p.inc.StartServerUtc)))).ToArray();
                for (int k = 1; k < xs.Length; k++) xs[k] = Math.Max(xs[k], xs[k - 1] + LiveMarks.MarkWidth);
                if (xs.Length > 0) xs[^1] = Math.Min(xs[^1], PlotWidth - LiveMarks.MarkWidth);
                for (int k = xs.Length - 2; k >= 0; k--) xs[k] = Math.Min(xs[k], xs[k + 1] - LiveMarks.MarkWidth);
                for (int k = 0; k < xs.Length; k++)
                {
                    var x = Math.Max(0, xs[k]);
                    placed.Add(new LiveLaneMark(CssSvgNum.F(x), CssSvgNum.F(LiveMarks.MarkWidth), "live-lane-mark", order[k].idx));
                }
            }

            // 4.2: the cursor, at the pinned sample's own time, in both lanes.
            if (cursorUtc is { } cu && cu >= start && cu <= newest)
            {
                var cx = CssSvgNum.F(X(cu));
                work = work with { Cursor = new LiveLaneLine(cx, CssSvgNum.F(0), cx, CssSvgNum.F(LaneHeight), "live-lane-cursor") };
                cpu = cpu with { Cursor = new LiveLaneLine(cx, CssSvgNum.F(0), cx, CssSvgNum.F(LaneHeight), "live-lane-cursor") };
            }

            // ── Time axis: a tick at every whole minute of the server's local clock (brief 4.1, O5; X7 pattern) ──
            var offset = samples[^1].ServerLocal is { } local ? local - newest : TimeSpan.Zero;
            var ticks = new List<LiveLaneTick>();
            var startLocal = start + offset;
            var m = new DateTime(startLocal.Year, startLocal.Month, startLocal.Day, startLocal.Hour, startLocal.Minute, 0, startLocal.Kind);
            if (m < startLocal) m = m.AddMinutes(1);
            for (; m <= newest + offset; m = m.AddMinutes(1))
                ticks.Add(new LiveLaneTick(CssSvgNum.F(X(m - offset)), m.ToString("HH':'mm", CultureInfo.InvariantCulture))
                {
                    Frac = (X(m - offset) / PlotWidth).ToString("0.####", CultureInfo.InvariantCulture),   // V2: the HTML label's place
                });

            return new LiveLanesShape(work, cpu, ticks, true, machineLegend)
            {
                Marks = placed, CoreNote = coreNote, CoreLabel = coreLabel, CoreFrac = coreFrac,
            };
        }

        /// <summary>
        /// unit <see cref="WorkUnit"/>. The half is written with no decimals when whole and one decimal otherwise (25 gives
        /// "12.5"), invariant culture (Y7).
        /// </summary>
        private static LiveLaneYAxis WorkYAxis(int top)
        {
            var half = top % 2 == 0
                ? (top / 2).ToString(CultureInfo.InvariantCulture)
                : (top / 2.0).ToString("0.0", CultureInfo.InvariantCulture);
            return new LiveLaneYAxis(top.ToString(CultureInfo.InvariantCulture), half, "0", WorkUnit);
        }

        private static LiveLaneYAxis CpuYAxis => new("100%", "50%", "0%", "");

        /// <summary>
        /// Rows Y1, Y4: a lane with its y axis and its two grid lines, at the half and the top of the lane's scale (both lanes'
        /// scales run from 0 at the lane's floor to the top at y 0, so the lines sit at half the lane height and at 0).
        /// </summary>
        private static LiveLane WithYAxis(LiveLane lane, LiveLaneYAxis axis) => lane with
        {
            YAxis = axis,
            Grid = new[]
            {
                new LiveLaneLine(CssSvgNum.F(0), CssSvgNum.F(LaneHeight / 2.0), CssSvgNum.F(PlotWidth), CssSvgNum.F(LaneHeight / 2.0), GridClass),
                new LiveLaneLine(CssSvgNum.F(0), CssSvgNum.F(0), CssSvgNum.F(PlotWidth), CssSvgNum.F(0), GridClass),
            },
        };

        private static int CountOf(LiveBandCounts c, LiveBand band) => band switch
        {
            LiveBand.OnCpu => c.OnCpu,
            LiveBand.WaitingForCpu => c.WaitingForCpu,
            LiveBand.Disk => c.Disk,
            LiveBand.LogWrite => c.LogWrite,
            LiveBand.Other => c.Other,
            LiveBand.Blocked => c.Blocked,
            LiveBand.IdleInTransaction => c.IdleInTransaction,
            _ => 0,
        };

        private static LiveLaneBox Box(double x1, double x2, int height, string cls) =>
            new(CssSvgNum.F(x1), CssSvgNum.F(0), CssSvgNum.F(Math.Max(0, x2 - x1)), CssSvgNum.F(height), cls);

        private static string Pt(double x, double y) => CssSvgNum.F(x) + " " + CssSvgNum.F(y);

        // Every coordinate and number leaves this class through CssSvgNum.F: invariant culture, at most two
        // decimals, never "-0" (K2, lane antigravity-waves-1-7-land; the private copy was folded into it).
        // Guard: CssSvgNumTests.The_live_shape_builders_have_no_formatter_of_their_own.
    }

    /// <summary>
    /// Step 2b, 4.3 (critic rulings F11, S11, rest builder stop ruling Y2; rows M1 to M7): saved blocking events as
    /// incidents placed on the lanes' server clock. Pure: events in, incidents out; it reads nothing.
    /// </summary>
    public static class LiveMarks
    {
        /// <summary>The read's row cap (row M6): this many rows back means "some marks not shown".</summary>
        public const int MaxRows = 2000;

        /// <summary>Two saved rows of one pair are one incident when their starts agree within this (S11).</summary>
        public static readonly TimeSpan SameIncident = TimeSpan.FromSeconds(2);

        /// <summary>A mark's width in SVG user units; marks closer than this are moved apart (row M2).</summary>
        public const int MarkWidth = 6;

        /// <summary>
        /// Normalises any <see cref="BlockingEvent.CapturedUtc"/> to UTC before arithmetic.
        /// BlockingHistoryService.MapRow now preserves DateTimeKind.Utc via RoundtripKind;
        /// this defensive helper still converts Local and marks Unspecified as UTC for callers
        /// constructing synthetic events.
        /// </summary>
        public static DateTime AsUtc(DateTime captured) => captured.Kind switch
        {
            DateTimeKind.Local => captured.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(captured, DateTimeKind.Utc),
            _ => captured,
        };

        /// <summary>
        /// The window the page reads (S11): from the newest sample's server time less 15 minutes, moved onto the app clock
        /// (plus the offset), less one hour (an incident saved later than it started), up to the app's now.
        /// </summary>
        public static DateTime ReadFromUtc(LiveSample newest)
        {
            if (newest?.ServerUtc is not { } su) throw new ArgumentException("a Data sample is needed", nameof(newest));
            return su - LiveSampleMath.RingSpan + Offset(newest) - TimeSpan.FromHours(1);
        }

        /// <summary>Row M5: the app clock less the server clock, from the newest sample (its MadeUtc less its ServerUtc).</summary>
        public static TimeSpan Offset(LiveSample newest) =>
            newest?.ServerUtc is { } su ? DateTime.SpecifyKind(newest.MadeUtc, DateTimeKind.Utc) - su : TimeSpan.Zero;

        /// <summary>
        /// Rows M1 to M5, M7: the incidents of <paramref name="events"/> (one saved row per poll, no dedupe). An incident is
        /// one (BlockerSpid, BlockedSpid) pair whose start, CapturedUtc less DurationSeconds less the clock offset, agrees
        /// within <see cref="SameIncident"/> with the incident's earliest. Its mark sits at that earliest start on the
        /// server's clock; the detail is the row with the longest duration. Oldest first. Incidents that ended before
        /// <paramref name="windowStartUtc"/> are left out.
        /// </summary>
        public static IReadOnlyList<LiveMarkIncident> Incidents(IEnumerable<BlockingEvent> events, TimeSpan offset, DateTime windowStartUtc)
        {
            if (events == null) throw new ArgumentNullException(nameof(events));
            var rows = events.Select(e => (Event: e, End: AsUtc(e.CapturedUtc) - offset))
                .Select(x => (x.Event, x.End, Start: x.End - TimeSpan.FromSeconds(Math.Max(0, x.Event.DurationSeconds))))
                .OrderBy(x => x.Start).ToList();
            var open = new List<(int Blocker, int Blocked, DateTime Start, DateTime End, BlockingEvent Longest)>();
            foreach (var r in rows)
            {
                int at = open.FindIndex(o => o.Blocker == r.Event.BlockerSpid && o.Blocked == r.Event.BlockedSpid
                                            && (r.Start - o.Start).Duration() <= SameIncident);
                if (at < 0) { open.Add((r.Event.BlockerSpid, r.Event.BlockedSpid, r.Start, r.End, r.Event)); continue; }
                var o = open[at];
                open[at] = (o.Blocker, o.Blocked, o.Start, r.End > o.End ? r.End : o.End,
                    r.Event.DurationSeconds > o.Longest.DurationSeconds ? r.Event : o.Longest);
            }
            return open.Where(o => o.End >= windowStartUtc)
                .Select(o => new LiveMarkIncident(o.Start, o.Longest)).ToList();
        }
    }

    /// <summary>One blocking incident: where its mark sits (its start on the server's UTC clock) and the row the detail shows.</summary>
    public sealed record LiveMarkIncident(DateTime StartServerUtc, BlockingEvent Detail);

    /// <summary>A mark on the time axis: its x and width (invariant-culture strings), its class and the incident's index.</summary>
    public sealed record LiveLaneMark(string X, string Width, string Class, int Index);

    public sealed record LiveLanesShape(LiveLane Work, LiveLane Cpu, IReadOnlyList<LiveLaneTick> Ticks, bool HasData,
        string MachineCpuLegend)
    {
        /// <summary>Step 2b, 4.3: the blocking marks on the time axis, oldest first.</summary>
        public IReadOnlyList<LiveLaneMark> Marks { get; init; } = Array.Empty<LiveLaneMark>();

        public string CoreNote { get; init; } = "";

        public string CoreLabel { get; init; } = "";

        public string CoreFrac { get; init; } = "0";
    }

    /// <summary>One lane: its viewBox, the "not kept" and "not read" boxes, its areas, lines and lone points, and its scale's top label.</summary>
    public sealed record LiveLane(string ViewBox, IReadOnlyList<LiveLaneBox> NotKept, IReadOnlyList<LiveLaneBox> NotRead,
        IReadOnlyList<LiveLanePolygon> Areas, IReadOnlyList<LiveLanePolyline> Lines, IReadOnlyList<LiveLanePoint> Points,
        LiveLaneLine? CoreLine, string YMaxLabel)
    {
        /// <summary>Step 2b, 4.2: the pinned sample's vertical line; null when Live or outside the window.</summary>
        public LiveLaneLine? Cursor { get; init; }

        /// <summary>Rows Y1 to Y4: the lane's y-axis labels, drawn as HTML beside the stretched SVG (2b's V2).</summary>
        public LiveLaneYAxis YAxis { get; init; } = new("", "", "", "");

        /// <summary>Rows Y1, Y4: the two faint grid lines, at the half and the top of the scale.</summary>
        public IReadOnlyList<LiveLaneLine> Grid { get; init; } = Array.Empty<LiveLaneLine>();
    }

    /// <summary>
    /// Adrian's lane-axis request (rows Y1 to Y7): one lane's y-axis labels, top to bottom, and the unit under the top label
    /// </summary>
    public sealed record LiveLaneYAxis(string Top, string Half, string Bottom, string Unit);

    /// <summary>A rectangle; every value an invariant-culture string.</summary>
    public sealed record LiveLaneBox(string X, string Y, string Width, string Height, string Class);

    public sealed record LiveLanePolygon(string Points, string Class);

    /// <summary>A line through real samples.</summary>
    public sealed record LiveLanePolyline(string Points, string Class);

    /// <summary>A sample with no joined neighbour (row L2), drawn as a dot.</summary>
    public sealed record LiveLanePoint(string Cx, string Cy, string Class);

    public sealed record LiveLaneLine(string X1, string Y1, string X2, string Y2, string Class);

    /// <summary>A time-axis tick and its label, "HH:mm" on the monitored server's own clock.</summary>
    public sealed record LiveLaneTick(string X, string Label)
    {
        /// <summary>Render ruling V2: the label's x as a fraction of the width, 0 to 1 (liveLanes.js layoutAxis places it).</summary>
        public string Frac { get; init; } = "0";
    }
}
