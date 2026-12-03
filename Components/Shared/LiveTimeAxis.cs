/* In the name of God, the Merciful, the Compassionate */

using System;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// ruling C3-H4 widened it; meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step4a-live-timeline-tiles.md).
    ///
    /// <para>INVARIANT: every timeline drawing and the cursor use ONE window (the 15 minutes up to the newest sample,
    /// <see cref="LiveSampleMath.RingSpan"/>) and ONE time-to-x map with its inverse. Callers: LiveLaneGeometry.Build (the
    /// lanes), LiveSessionHistory.Of (the card's strip, with its own anchor), LiveCursor.Pin (the inverse: a click's fraction to
    /// a time), the page's marks read (SessionsTimeline.razor, its window start) and LiveTileLayout (the tiles' sparklines and
    /// cursor dot), so the tiles' dot sits where Pin reads a click. Guard: LiveTimeAxisTests.C3_H4_no_live_drawing_maps_time_outside_the_one_axis
    /// (a TRIPWIRE over characters: no "RingSpan.TotalMilliseconds" or "RingSpan.Ticks" in Components/Shared/Live*.cs outside
    /// this file); 2b's geometry tests and step 3's history tests stay green unchanged.</para>
    /// </summary>
    public static class LiveTimeAxis
    {
        /// <summary>The window's left edge: <paramref name="newest"/> less the ring's span.</summary>
        public static DateTime Start(DateTime newest) => newest - LiveSampleMath.RingSpan;

        /// <summary>The x of <paramref name="t"/> in a plot <paramref name="width"/> wide whose window starts at <paramref name="start"/>.</summary>
        public static double X(DateTime t, DateTime start, double width) =>
            width * (t - start).TotalMilliseconds / LiveSampleMath.RingSpan.TotalMilliseconds;

        /// <summary>The width a span of time takes in a plot <paramref name="width"/> wide.</summary>
        public static double Width(TimeSpan span, double width) =>
            width * span.TotalMilliseconds / LiveSampleMath.RingSpan.TotalMilliseconds;

        /// <summary>The inverse of <see cref="X"/>: the time at <paramref name="fraction"/> (0 = left edge, 1 = right edge) of the window ending at <paramref name="newest"/>.</summary>
        public static DateTime At(double fraction, DateTime newest) =>
            Start(newest) + TimeSpan.FromTicks((long)(LiveSampleMath.RingSpan.Ticks * fraction));
    }
}
