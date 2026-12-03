/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// The live timeline's bubbles for ONE sample as plain shapes (lane live-sessions-timeline-bubbles, step 3, small
    /// build; meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md, section 4.1 with
    /// critic rulings F6, F14, F16, F18, F20, S4, S5, S6, S13, C3-M2; shape rows BB1 to BB24). Pure: the shown sample in,
    /// the shapes out; no service, no renderer, no mutable static field. <c>LiveBubbles.razor</c> only draws what this
    /// returns.
    ///
    /// <para>INVARIANT B2: a bubble placed by a reading sits at THAT sample's rates for that session (x = reads a second,
    /// y = CPU ms a second, both log scales, clamped to the plot); no jitter, no collision push, no smoothing, and two equal
    /// readings share one place (row BB7). A row with no rate is in the "no rate yet" column, never at the origin (BB3,
    /// BB21). A blocked row is NOT placed by its rates: it sits on a ring round its direct blocker, at a place that is not
    /// a reading (rows BB8, BB18); only the members of a blocking cycle sit at their own readings (BB16).</para>
    ///
    /// <para>INVARIANT B5 / X7: every value this returns for an SVG attribute or a text is a string already written with
    /// <see cref="CultureInfo.InvariantCulture"/>; the returned types hold only string, int, bool or enum properties (S5:
    /// a bubble carries its row index and session id, never a <see cref="LiveSessionKey"/> or a DateTime). Pinned by
    /// LiveLaneGeometryTests (the reflection walk over this type's public methods, and the de-DE enumeration) and by
    /// LiveBubbleLayoutTests (rows BB1 to BB24).</para>
    /// </summary>
    public static class LiveBubbleLayout
    {
        /// <summary>The drawing's size in SVG user units (default aspect ratio: circles stay round).</summary>
        public const int ViewWidth = 1000;
        /// <inheritdoc cref="ViewWidth"/>
        public const int ViewHeight = 420;

        /// <summary>S6: the plot rectangle, x 80 to 1000, y 12 to 380.</summary>
        public const int PlotLeft = 80;
        /// <inheritdoc cref="PlotLeft"/>
        public const int PlotRight = 1000;
        /// <inheritdoc cref="PlotLeft"/>
        public const int PlotTop = 12;
        /// <inheritdoc cref="PlotLeft"/>
        public const int PlotBottom = 380;

        /// <summary>4.1: the reads axis runs from 1 to 10^7 a second.</summary>
        public const int ReadsDecades = 7;

        /// <summary>4.1: one core's CPU, in ms a second (the dashed line); the y axis tops at this times the core count.</summary>
        public const int CoreCpuMs = 1000;

        /// <summary>4.1 (row BB13): the core count the y axis uses when the sample has none.</summary>
        public const int CoresWhenUnknown = 64;

        /// <summary>S6: a satellite (a blocked row on a ring) is drawn at this fixed radius.</summary>
        public const int SatelliteRadius = 6;

        /// <summary>S6: ring k (k = 1, 2, ...) has radius FirstRing + RingStep (k - 1).</summary>
        public const int FirstRing = 40;
        /// <inheritdoc cref="FirstRing"/>
        public const int RingStep = 14;

        /// <summary>S6: ring k holds floor(2 pi r / RingSpacing) satellites (17, 24, 30, 36, 43, 49: 199 in 6 rings).</summary>
        public const int RingSpacing = 14;

        /// <summary>S6: a satellite's centre is clamped this far inside the plot rectangle ([86, 994] x [18, 374]).</summary>
        public const int SatelliteInset = 6;

        /// <summary>F14, S6: the "no rate yet" column: fixed radius 8, x 20, 40 and (BB25 ruling (b)) 60, rows 16 apart from y 20, 22 a column.</summary>
        public const int NoRateRadius = 8;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRateFirstX = 20;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRateColumnStep = 20;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRateFirstY = 20;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRateRowStep = 16;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRatePerColumn = 22;
        /// <inheritdoc cref="NoRateRadius"/>
        public const int NoRateColumns = 3;

        /// <summary>4.1: a bubble's radius is 8 + 4 log10(1 + elapsed seconds), at most 28.</summary>
        public const int MinRadius = 8;
        /// <inheritdoc cref="MinRadius"/>
        public const int MaxRadius = 28;

        /// <summary>Row BB1: the words when there is no sample to draw.</summary>
        public const string NoSampleYet = "no sample yet";

        /// <summary>The column's label and a missing rate's words.</summary>
        public const string NoRateYet = "no rate yet";

        /// <summary>
        /// The bubbles of <paramref name="shown"/> (the pinned sample, or the live one; null or not a Data sample: row BB1).
        /// <paramref name="selected"/> rings the selected session's bubble and keeps it out of the "+N more" cut (S4).
        /// </summary>
        public static LiveBubblesShape Build(LiveSample? shown, LiveSessionKey? selected = null)
        {
            var viewBox = "0 0 " + ViewWidth.ToString(CultureInfo.InvariantCulture) + " " + ViewHeight.ToString(CultureInfo.InvariantCulture);
            if (shown == null || shown.Kind != LiveSampleKind.Data)
                return new LiveBubblesShape(false, viewBox, NoSampleYet, Array.Empty<LiveBubble>(), Array.Empty<LiveBubbleLine>(),
                    Array.Empty<LiveBubbleLine>(), Array.Empty<LiveBubbleText>(), "", "", "", Array.Empty<LiveBubbleChip>());

            var rows = shown.Rows;
            var cores = shown.CpuCount is { } c && c > 0 ? c : CoresWhenUnknown;
            double cpuTop = (double)CoreCpuMs * cores;

            // Who is a bubble (4.1), and who is a strip chip (F18).
            var node = new Dictionary<int, int>();   // session id -> row index
            var holders = new List<int>();
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (IsBubble(row)) node.TryAdd(row.Session.SessionId, i);
                else if (IsHolder(row)) holders.Add(i);
            }

            bool IsSelected(LiveSessionRow row) =>
                selected is { } k && k.SessionId == row.Session.SessionId && k.LoginTime == row.Session.LoginTime;

            // F6: a cycle member is a row whose blocker chain, inside the sample's bubbles, returns to it. Bounded walk.
            bool InCycle(int sid)
            {
                var seen = new HashSet<int>();
                var cur = sid;
                while (true)
                {
                    if (rows[node[cur]].Blocker is not { } b || !node.ContainsKey(b)) return false;
                    if (b == sid) return true;
                    if (!seen.Add(b)) return false;
                    cur = b;
                }
            }

            var cycle = new HashSet<int>(node.Keys.Where(InCycle));
            var children = new Dictionary<int, List<int>>();   // blocker id (a bubble or a placeholder) -> its satellites
            var placeholders = new SortedSet<int>();
            var roots = new List<int>();
            foreach (var (sid, idx) in node)
            {
                var row = rows[idx];
                if (row.Blocker is { } b && !cycle.Contains(sid))
                {
                    if (!children.TryGetValue(b, out var list)) children[b] = list = new List<int>();
                    list.Add(sid);
                    if (!node.ContainsKey(b)) placeholders.Add(b);   // BB10, S4: the blocker is not in this sample
                }
                else roots.Add(sid);
            }

            var centre = new Dictionary<int, (double X, double Y)>();
            var drawn = new List<(double R, int Sid, LiveBubble Bubble)>();
            var links = new List<LiveBubbleLine>();

            // Roots placed by their readings; the rest go to the "no rate yet" column in S4's order.
            var columnHeads = new List<int>();
            var columnSelected = new List<int>();
            var columnRest = new List<int>();
            foreach (var sid in roots.OrderBy(s => s))
            {
                var row = rows[node[sid]];
                if (HasRate(row))
                {
                    var x = XOf(row.ReadsPerSecond!.Value);
                    var y = YOf(row.CpuMsPerSecond!.Value, cpuTop);
                    centre[sid] = (x, y);
                    var r = RadiusOf(row, shown);
                    drawn.Add((r, sid, NodeBubble(row, node[sid], x, y, r, row.RateIsFloor, IsSelected(row), LiveBubblePlace.Reading)));
                }
                else if (row.IsHeadBlocker || cycle.Contains(sid)) columnHeads.Add(sid);
                else if (IsSelected(row)) columnSelected.Add(sid);
                else columnRest.Add(sid);
            }

            int slot = 0;
            (double X, double Y) NextSlot()
            {
                int col = slot / NoRatePerColumn % NoRateColumns;   // groups 1 to 3 are never cut: past 66 they wrap and may overlap (BB25 (b))
                var at = (NoRateFirstX + NoRateColumnStep * col, NoRateFirstY + NoRateRowStep * (slot % NoRatePerColumn));
                slot++;
                return (at.Item1, at.Item2);
            }
            foreach (var p in placeholders)
            {
                var at = NextSlot();
                centre[p] = at;
                drawn.Add((NoRateRadius, p, new LiveBubble("p" + I(p), -1, p, CssSvgNum.F(at.X), CssSvgNum.F(at.Y), CssSvgNum.F(NoRateRadius),
                    "live-bubble live-bubble-placeholder", "session " + I(p) + ": not in this sample", false, LiveBubblePlace.Placeholder)));
            }
            foreach (var sid in columnHeads.Concat(columnSelected))
                PlaceInColumn(sid);
            int room = Math.Max(0, NoRatePerColumn * NoRateColumns - slot);
            foreach (var sid in columnRest.Take(room))
                PlaceInColumn(sid);
            int more = Math.Max(0, columnRest.Count - room);

            void PlaceInColumn(int sid)
            {
                var row = rows[node[sid]];
                var at = NextSlot();
                centre[sid] = at;
                drawn.Add((NoRateRadius, sid, NodeBubble(row, node[sid], at.X, at.Y, NoRateRadius, false, IsSelected(row), LiveBubblePlace.NoRate)));
            }

            // F6, S6, render ruling V1: satellites on rings round their direct blocker, breadth first from the placed roots.
            // Satellites are never clamped one by one: each ring's satellites go evenly over the ARC of angles whose centres
            // stay inside the plot rectangle (RingArc), from the arc's first angle clockwise from the top; a ring holds at most
            // floor(arc length / RingSpacing) and the rest go outward. Only a blocker whose rings all have an empty arc up to
            // MaxRingRadius (cannot happen for a centre inside the rectangle; LiveBubbleLayoutTests pins it) falls back to the clamp.
            var queue = new Queue<int>(centre.Keys.OrderBy(k => k));
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                if (!children.TryGetValue(parent, out var kids)) continue;
                var (px, py) = centre[parent];
                kids.Sort();
                int placed = 0;
                for (int ring = 0; placed < kids.Count; ring++)
                {
                    double radius = FirstRing + RingStep * ring;
                    bool fallback = radius > MaxRingRadius;
                    var (start, span) = fallback ? (0.0, 2 * Math.PI) : RingArc(px, py, radius);
                    int capacity = (int)Math.Floor(radius * span / RingSpacing + 1e-9);
                    if (fallback) capacity = Math.Max(1, capacity);
                    int onRing = Math.Min(capacity, kids.Count - placed);
                    for (int j = 0; j < onRing; j++)
                    {
                        var sid = kids[placed + j];
                        if (centre.ContainsKey(sid)) continue;   // defensive: a row is placed once
                        double angle = start + span * j / onRing;   // evenly over the arc, from its first angle clockwise from the top (SVG's y runs down)
                        double x = px + radius * Math.Sin(angle);
                        double y = py - radius * Math.Cos(angle);
                        if (fallback)
                        {
                            x = Clamp(x, PlotLeft + SatelliteInset, PlotRight - SatelliteInset);
                            y = Clamp(y, PlotTop + SatelliteInset, PlotBottom - SatelliteInset);
                        }
                        centre[sid] = (x, y);
                        var row = rows[node[sid]];
                        drawn.Add((SatelliteRadius, sid, NodeBubble(row, node[sid], x, y, SatelliteRadius, false, IsSelected(row), LiveBubblePlace.Satellite)));
                        links.Add(new LiveBubbleLine(CssSvgNum.F(x), CssSvgNum.F(y), CssSvgNum.F(px), CssSvgNum.F(py), "live-bubble-link", sid, parent));
                        queue.Enqueue(sid);
                    }
                    placed += onRing;
                }
            }

            // F6 (row BB16): a cycle's members are joined to their blockers.
            foreach (var sid in cycle.OrderBy(s => s))
            {
                var b = rows[node[sid]].Blocker!.Value;
                if (centre.TryGetValue(sid, out var a) && centre.TryGetValue(b, out var z))
                    links.Add(new LiveBubbleLine(CssSvgNum.F(a.X), CssSvgNum.F(a.Y), CssSvgNum.F(z.X), CssSvgNum.F(z.Y), "live-bubble-link", sid, b));
            }

            // 4.1: larger radius first, so smaller ones draw on top; equal radii by session id. Nothing is moved.
            var bubbles = drawn.OrderByDescending(d => d.R).ThenBy(d => d.Sid).Select(d => d.Bubble).ToList();

            var (guides, labels) = Axes(cpuTop);
            var moreText = more > 0 ? "+" + I(more) + " more" : "";
            if (moreText.Length > 0)
                labels.Add(new LiveBubbleText(CssSvgNum.F(NoRateFirstX + NoRateColumnStep / 2.0),
                    CssSvgNum.F(NoRateFirstY + NoRateRowStep * NoRatePerColumn), moreText, "live-bubble-label live-bubble-label-x"));

            var chips = holders.OrderBy(i => rows[i].Session.SessionId).Select(i =>
            {
                var row = rows[i];
                return new LiveBubbleChip(KeyOf(row), i, row.Session.SessionId,
                    I(row.Session.SessionId) + " " + row.Session.ProgramName, IsSelected(row));
            }).ToList();

            return new LiveBubblesShape(true, viewBox, "", bubbles, links, guides, labels, moreText,
                "Sleeping: " + I(shown.Sleepers), "Holding a transaction: " + I(chips.Count), chips);
        }

        /// <summary>Render ruling V1: a ring larger than this has no arc left inside the plot; satellites past it are clamped (the fallback).</summary>
        public const int MaxRingRadius = 1100;

        /// <summary>
        /// Render ruling V1 (rows BB26, BB27): the longest run of angles (radians, from the top, clockwise) on the circle of
        /// <paramref name="radius"/> round (<paramref name="cx"/>, <paramref name="cy"/>) whose points stay inside the
        /// satellite rectangle [86, 994] x [18, 374]; (start, span). A whole circle inside is (0, 2 pi): the top first, as
        /// before. Sampled at a quarter of a degree; span 0 when no point is inside.
        /// </summary>
        internal static (double Start, double Span) RingArc(double cx, double cy, double radius)
        {
            const int steps = 1440;
            double lo = PlotLeft + SatelliteInset, hi = PlotRight - SatelliteInset, top = PlotTop + SatelliteInset, bottom = PlotBottom - SatelliteInset;
            var inside = new bool[steps];
            int count = 0;
            for (int i = 0; i < steps; i++)
            {
                double a = 2 * Math.PI * i / steps;
                double x = cx + radius * Math.Sin(a), y = cy - radius * Math.Cos(a);
                inside[i] = x >= lo - 1e-9 && x <= hi + 1e-9 && y >= top - 1e-9 && y <= bottom + 1e-9;
                if (inside[i]) count++;
            }
            if (count == steps) return (0, 2 * Math.PI);
            if (count == 0) return (0, 0);
            int bestStart = 0, bestLen = 0;
            for (int i = 0; i < steps; i++)
            {
                if (!inside[i] || inside[(i - 1 + steps) % steps]) continue;   // i starts a run (clockwise)
                int len = 0;
                while (len < steps && inside[(i + len) % steps]) len++;
                if (len > bestLen) { bestLen = len; bestStart = i; }
            }
            // The run's sampled ends are inside; its span runs from its first inside sample to its last.
            return (2 * Math.PI * bestStart / steps, 2 * Math.PI * Math.Max(0, bestLen - 1) / steps);
        }

        /// <summary>4.1: a working band, or a head blocker whatever its band.</summary>
        private static bool IsBubble(LiveSessionRow row) =>
            row.IsHeadBlocker || row.Band is LiveBand.OnCpu or LiveBand.WaitingForCpu or LiveBand.Disk
                or LiveBand.LogWrite or LiveBand.Other or LiveBand.Blocked;

        /// <summary>F18: an idle row (in a transaction, or an idle wait) holding a transaction and blocking nobody.</summary>
        private static bool IsHolder(LiveSessionRow row) =>
            row.OpenTransactionCount > 0 && row.ChainCount == 0 && !row.IsHeadBlocker
            && row.Band is LiveBand.IdleInTransaction or LiveBand.IdleWait;

        private static bool HasRate(LiveSessionRow row) =>
            row.CpuMsPerSecond is { } cpu && row.ReadsPerSecond is { } reads && !float.IsNaN(cpu) && !float.IsNaN(reads);

        /// <summary>4.1, F14: reads a second on log10 from 1 to 10^7 over x 80 to 1000; under 1 sits at 1; above is clamped.</summary>
        private static double XOf(float reads)
        {
            double log = Math.Min(ReadsDecades, Math.Log10(Math.Max(1.0, reads)));
            return PlotLeft + (PlotRight - PlotLeft) * log / ReadsDecades;
        }

        /// <summary>4.1 (rows BB6, BB13): CPU ms a second on log10 from 1 to the top over y 380 to 12; above is clamped.</summary>
        private static double YOf(float cpu, double top)
        {
            double logTop = Math.Log10(top);
            double log = Math.Min(logTop, Math.Log10(Math.Max(1.0, cpu)));
            return PlotBottom - (PlotBottom - PlotTop) * log / logTop;
        }

        /// <summary>
        /// 4.1, F20: 8 + 4 log10(1 + elapsed seconds), at most 28; elapsed = the sample's server-local clock less the request's
        /// start (both the server's local clock); a head blocker with no request uses its last request's start; else 8.
        /// </summary>
        private static double RadiusOf(LiveSessionRow row, LiveSample shown)
        {
            if (shown.ServerLocal is not { } now) return MinRadius;
            DateTime? since = row.Request?.StartTime ?? (row.IsHeadBlocker ? row.LastRequestStartTime : null);
            if (since is not { } s) return MinRadius;
            var seconds = Math.Max(0, (now - s).TotalSeconds);
            return Math.Min(MaxRadius, MinRadius + 4 * Math.Log10(1 + seconds));
        }

        private static LiveBubble NodeBubble(LiveSessionRow row, int index, double x, double y, double r, bool floor, bool selected, LiveBubblePlace place)
        {
            // 4.1 Colour: one class source (X11); a head blocker with no request is hatched (the idle-in-transaction class).
            var band = row.IsHeadBlocker && row.Request == null ? LiveBand.IdleInTransaction : row.Band;
            var cls = "live-bubble " + LiveLaneGeometry.BandClass(band)
                      + (floor ? " live-bubble-floor" : "") + (selected ? " live-bubble-selected" : "");
            return new LiveBubble(KeyOf(row), index, row.Session.SessionId, CssSvgNum.F(x), CssSvgNum.F(y), CssSvgNum.F(r), cls, TitleOf(row), selected, place);
        }

        /// <summary>4.1: session id, band word, CPU a second, reads a second, wait and blocking, invariant culture (rate and wait through LiveCardText, the one writer: C3-M3 as the small-build gate amended it).</summary>
        private static string TitleOf(LiveSessionRow row)
        {
            var text = "session " + I(row.Session.SessionId) + ": " + SessionWaitBands.Label(row)
                       + "; CPU " + LiveCardText.Rate(row.CpuMsPerSecond, row.RateIsFloor, " ms/s")
                       + "; reads " + LiveCardText.Rate(row.ReadsPerSecond, row.RateIsFloor, "/s");
            if (row.WaitType != null) text += "; wait " + LiveCardText.Wait(row.WaitType, row.WaitTimeMs);
            if (row.Blocker is { } b) text += "; blocked by " + I(b);
            if (row.ChainCount > 0) text += "; blocks " + BlockingChainCount.Sessions(row.ChainCount, row.DirectCount);
            return text;
        }

        private static string KeyOf(LiveSessionRow row) =>
            I(row.Session.SessionId) + "@" + row.Session.LoginTime.Ticks.ToString(CultureInfo.InvariantCulture);

        /// <summary>F16: the axes, the one-core line and their SVG text labels, placed in user units.</summary>
        private static (List<LiveBubbleLine> Guides, List<LiveBubbleText> Labels) Axes(double cpuTop)
        {
            var guides = new List<LiveBubbleLine>
            {
                new(CssSvgNum.F(PlotLeft), CssSvgNum.F(PlotBottom), CssSvgNum.F(PlotRight), CssSvgNum.F(PlotBottom), "live-bubble-axis", 0, 0),
                new(CssSvgNum.F(PlotLeft), CssSvgNum.F(PlotTop), CssSvgNum.F(PlotLeft), CssSvgNum.F(PlotBottom), "live-bubble-axis", 0, 0),
            };
            var coreY = YOf(CoreCpuMs, cpuTop);
            guides.Add(new LiveBubbleLine(CssSvgNum.F(PlotLeft), CssSvgNum.F(coreY), CssSvgNum.F(PlotRight), CssSvgNum.F(coreY), "live-bubble-core", 0, 0));

            var labels = new List<LiveBubbleText>();
            for (int d = 0; d <= ReadsDecades; d++)
                labels.Add(new LiveBubbleText(CssSvgNum.F(XOf((float)Math.Pow(10, d))), CssSvgNum.F(PlotBottom + 20), Short(Math.Pow(10, d)), "live-bubble-label live-bubble-label-x"));
            int topDecade = (int)Math.Floor(Math.Log10(cpuTop) + 1e-9);
            for (int d = 0; d <= topDecade; d++)
                labels.Add(new LiveBubbleText(CssSvgNum.F(PlotLeft - 6), CssSvgNum.F(YOf((float)Math.Pow(10, d), cpuTop) + 4), Short(Math.Pow(10, d)), "live-bubble-label live-bubble-label-y"));
            if (Math.Abs(Math.Pow(10, topDecade) - cpuTop) > 0.5)
                labels.Add(new LiveBubbleText(CssSvgNum.F(PlotLeft - 6), CssSvgNum.F(PlotTop + 4), Short(cpuTop), "live-bubble-label live-bubble-label-y"));
            labels.Add(new LiveBubbleText(CssSvgNum.F(PlotRight - 4), CssSvgNum.F(coreY - 4), "1 core", "live-bubble-label live-bubble-label-y"));
            labels.Add(new LiveBubbleText(CssSvgNum.F(NoRateFirstX + NoRateColumnStep / 2.0), CssSvgNum.F(PlotBottom + 20), NoRateYet, "live-bubble-label live-bubble-label-x"));
            labels.Add(new LiveBubbleText(CssSvgNum.F((PlotLeft + PlotRight) / 2.0), CssSvgNum.F(ViewHeight - 4), "reads a second (log scale)", "live-bubble-label live-bubble-label-x"));
            labels.Add(new LiveBubbleText(CssSvgNum.F(PlotLeft + 6), CssSvgNum.F(PlotTop + 12), "CPU ms a second (log scale)", "live-bubble-label live-bubble-label-start"));
            return (guides, labels);
        }

        /// <summary>1, 10, 100, 1k, 10k, 100k, 1M, 10M; a top such as 22000 is "22k". Invariant.</summary>
        private static string Short(double v)
        {
            if (v >= 1_000_000) return (v / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture) + "M";
            if (v >= 1_000) return (v / 1_000).ToString("0.#", CultureInfo.InvariantCulture) + "k";
            return v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

        // Every coordinate and number leaves this class through CssSvgNum.F: invariant culture, at most two
        // decimals, never "-0" (K2, lane antigravity-waves-1-7-land; the private copy was folded into it).
        // Guard: CssSvgNumTests.The_live_shape_builders_have_no_formatter_of_their_own.
    }

    /// <summary>Where a bubble's place comes from (B2): its reading, the "no rate yet" column, a ring round its blocker, or a placeholder.</summary>
    public enum LiveBubblePlace { Reading, NoRate, Satellite, Placeholder }

    /// <summary>
    /// One sample's bubbles. <see cref="HasData"/> is false for no sample (row BB1, <see cref="EmptyText"/>). The strip:
    /// <see cref="SleepingText"/>, <see cref="HoldingText"/> and the holders' chips (F18).
    /// </summary>
    public sealed record LiveBubblesShape(bool HasData, string ViewBox, string EmptyText, IReadOnlyList<LiveBubble> Bubbles,
        IReadOnlyList<LiveBubbleLine> Links, IReadOnlyList<LiveBubbleLine> Guides, IReadOnlyList<LiveBubbleText> Labels,
        string MoreText, string SleepingText, string HoldingText, IReadOnlyList<LiveBubbleChip> Holders);

    /// <summary>
    /// One bubble, in draw order. <see cref="Key"/> is the razor's @key (session id and login time ticks; "p" + id for a
    /// placeholder). <see cref="RowIndex"/> is the row in the shown sample's Rows (-1 for a placeholder): the razor builds
    /// the selected session's key from that row (S5).
    /// </summary>
    public sealed record LiveBubble(string Key, int RowIndex, int SessionId, string Cx, string Cy, string R, string Class,
        string Title, bool Selected, LiveBubblePlace Place);

    /// <summary>A straight line: a link from a blocked bubble (<see cref="From"/>) to its blocker (<see cref="To"/>), or a guide (0, 0).</summary>
    public sealed record LiveBubbleLine(string X1, string Y1, string X2, string Y2, string Class, int From, int To);

    /// <summary>An SVG text label in user units (F16).</summary>
    public sealed record LiveBubbleText(string X, string Y, string Text, string Class);

    /// <summary>A strip chip for a session holding a transaction and blocking nobody (F18); a click selects it.</summary>
    public sealed record LiveBubbleChip(string Key, int RowIndex, int SessionId, string Text, bool Selected);
}
