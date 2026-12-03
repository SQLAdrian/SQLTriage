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
    /// The card's "its last 15 minutes" strip (lane live-sessions-timeline-bubbles, step 3, 4.3; meta
    /// evidence/live-sessions-timeline-2026-11-19/BRIEF-step3-live-timeline-bubbles.md with critic rulings F15, C3-M4; rows H1,
    /// H2). Pure and MEMORY ONLY (B1): the ring in, the cells out. One SVG rect per ring sample, over the same 15-minute window
    /// and x scale as the lanes (<see cref="LiveLaneGeometry"/>): the session's band class when it has a row in that sample,
    /// <see cref="NotWorkingClass"/> when it has none, <see cref="LiveLaneGeometry.NotKeptClass"/> when it has none and that
    /// sample dropped rows (it may have been one of them, H2). A break between samples (the one rule,
    /// <see cref="LiveLaneGeometry.Joined"/>) is a <see cref="LiveLaneGeometry.NotReadClass"/> cell ("gap"). Its CPU a second
    /// is a polyline over the samples that carry a rate, broken where a sample has none or the samples are not joined. Every
    /// string is invariant culture (X7; LiveLaneGeometryTests' walk and de-DE enumeration). Tests: LiveCardTests rows H1, H2.
    /// </summary>
    public static class LiveSessionHistory
    {
        /// <summary>The strip's drawing size in SVG user units (the plot is stretched to the card's width, as the lanes are).</summary>
        public const int Width = 1000;
        /// <inheritdoc cref="Width"/>
        public const int Height = 40;

        /// <summary>A sample in which the session has no row and the sample dropped none: "not working".</summary>
        public const string NotWorkingClass = "live-card-notworking";

        /// <summary>
        /// The history of <paramref name="key"/>'s session over <paramref name="ring"/> (oldest first, as the sampler keeps it),
        /// up to and including the sample at <paramref name="upToUtc"/> (card render ruling D2, row H3: the card passes the
        /// shown sample's ServerUtc, so while the cursor is pinned the strip and its "N of M" stop at the pinned sample, as the
        /// lanes' cursor and the bubbles do, X3 and K6). Null: the whole ring (nothing shown yet).
        /// </summary>
        public static LiveSessionHistoryShape Of(IReadOnlyList<LiveSample> ring, LiveSessionKey key, DateTime? upToUtc)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (key == null) throw new ArgumentNullException(nameof(key));
            var viewBox = "0 0 " + I(Width) + " " + I(Height);
            var samples = ring.Where(s => s.Kind == LiveSampleKind.Data && s.ServerUtc != null
                                          && (upToUtc is not { } cut || s.ServerUtc.Value <= cut)).ToList();
            if (samples.Count == 0)
                return new LiveSessionHistoryShape(viewBox, Array.Empty<LiveHistoryCell>(), Array.Empty<string>(), 0, 0, LiveCardText.NotInRing);

            var newest = samples[^1].ServerUtc!.Value;
            var start = LiveTimeAxis.Start(newest);   // C3-H4: the one window and x map (this strip keeps its own anchor)
            samples = samples.Where(s => s.ServerUtc!.Value >= start).ToList();
            double X(DateTime t) => LiveTimeAxis.X(t, start, Width);
            double TickWidth(LiveSample s) => LiveTimeAxis.Width(TimeSpan.FromSeconds(Math.Max(1, s.TickSeconds)), Width);

            var rows = samples.Select(s => s.Rows.FirstOrDefault(r => r.Session.SessionId == key.SessionId && r.Session.LoginTime == key.LoginTime)).ToList();
            float peak = rows.Where(r => r?.CpuMsPerSecond is { } c && !float.IsNaN(c)).Select(r => r!.CpuMsPerSecond!.Value).DefaultIfEmpty(0).Max();
            double top = Math.Max(1.0, peak);

            var cells = new List<LiveHistoryCell>();
            var lines = new List<string>();
            var line = new List<string>();
            int working = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                var right = X(s.ServerUtc!.Value);
                bool joined = i > 0 && LiveLaneGeometry.Joined(samples[i - 1], s);
                double left = joined ? X(samples[i - 1].ServerUtc!.Value) : right - TickWidth(s);
                if (i > 0 && !joined)
                {
                    var prev = X(samples[i - 1].ServerUtc!.Value);
                    if (left > prev) cells.Add(new LiveHistoryCell(CssSvgNum.F(prev), CssSvgNum.F(left - prev), LiveLaneGeometry.NotReadClass, LiveCardText.Gap, -1));
                    Flush();
                }
                left = Math.Max(0, left);
                var row = rows[i];
                string cls, title;
                if (row != null)
                {
                    if (IsWorkingBand(row.Band)) working++;   // gate round 1 ruling R6 (H1 restated): an idle holder's row is not "working"
                    cls = LiveLaneGeometry.BandClass(row.Band);
                    title = LiveCardText.ClockTime(s.ServerLocal) + ": " + SessionWaitBands.Label(row);
                    if (row.CpuMsPerSecond is { } c && !float.IsNaN(c))
                        line.Add(CssSvgNum.F(right) + "," + CssSvgNum.F(Height - (Height - 2) * Math.Min(1.0, c / top)));
                    else Flush();
                }
                else
                {
                    cls = s.RowsDropped > 0 ? LiveLaneGeometry.NotKeptClass : NotWorkingClass;
                    title = LiveCardText.ClockTime(s.ServerLocal) + ": " + (s.RowsDropped > 0 ? LiveCardText.NotKept(s.RowsDropped) : LiveCardText.NotWorking);
                    Flush();
                }
                cells.Add(new LiveHistoryCell(CssSvgNum.F(left), CssSvgNum.F(Math.Max(0.5, right - left)), cls, title, i));
            }
            Flush();
            return new LiveSessionHistoryShape(viewBox, cells, lines, samples.Count, working,
                LiveCardText.HistorySummary(working, samples.Count, peak > 0 ? peak : null));

            void Flush()
            {
                if (line.Count > 1) lines.Add(string.Join(" ", line));
                line.Clear();
            }
        }

        /// <summary>Row H1 (restated, gate round 1 ruling R6): the bands the summary counts as "working".</summary>
        private static bool IsWorkingBand(LiveBand band) =>
            band is LiveBand.OnCpu or LiveBand.WaitingForCpu or LiveBand.Disk or LiveBand.LogWrite or LiveBand.Other or LiveBand.Blocked;

        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

        // Every coordinate and number leaves this class through CssSvgNum.F: invariant culture, at most two
        // decimals, never "-0" (K2, lane antigravity-waves-1-7-land; the private copy was folded into it).
        // Guard: CssSvgNumTests.The_live_shape_builders_have_no_formatter_of_their_own.
    }

    /// <summary>
    /// The card's history strip: one <see cref="LiveHistoryCell"/> per ring sample (plus a "gap" cell per break), the CPU
    /// polylines (SVG points strings), how many samples the window holds and in how many the session's row had a working band
    /// (not idle in a transaction, row H1), and a summary.
    /// </summary>
    public sealed record LiveSessionHistoryShape(string ViewBox, IReadOnlyList<LiveHistoryCell> Cells, IReadOnlyList<string> CpuLines,
        int Samples, int Working, string Summary);

    /// <summary>One SVG rect of the history (C3-M4): its x and width in user units, its class and title; <see cref="SampleIndex"/> -1 for a gap.</summary>
    public sealed record LiveHistoryCell(string X, string Width, string Class, string Title, int SampleIndex);
}
