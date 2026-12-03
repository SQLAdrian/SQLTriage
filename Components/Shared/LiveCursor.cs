/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// The live timeline's cursor (lane live-sessions-timeline-lanes, step 2b, section 4.2 with critic rulings F7, F12, S14;
    /// meta evidence/live-sessions-timeline-2026-11-19/BRIEF-step2b-live-timeline-lanes.md). Rows K1 to K5 are its fixtures
    /// (LiveCursorTests).
    ///
    /// <para>INVARIANT U1: the cursor never queries the monitored server. It reads only the ring it is handed (the
    /// sampler's memory) and holds no service; LiveCursorTests.U1_X8_the_cursor_and_the_pages_handlers_reach_no_server_batch
    /// walks the IL from <see cref="Pin"/>, <see cref="Step"/>, <see cref="Resolve"/> and the page's handlers and finds no
    /// method that builds a SQL command. No mutable static field (review 3 ruling X13).</para>
    ///
    /// <para>State: <see cref="PinnedUtc"/> null is Live. A pin is a sample's own ServerUtc. A click maps its fraction
    /// against the window of the LAST render (<see cref="Rendered"/> stores that window's newest), so a sample that arrives
    /// between the render and the click does not move what was clicked.</para>
    /// </summary>
    public sealed class LiveCursor
    {
        private bool _moved;

        /// <summary>The pinned sample's ServerUtc; null = Live.</summary>
        public DateTime? PinnedUtc { get; private set; }

        /// <summary>The newest ServerUtc of the ring the lanes were last drawn from (null before the first render).</summary>
        public DateTime? RenderedNewestUtc { get; private set; }

        /// <summary>Records the window the lanes were drawn with (their right edge is the ring's newest sample).</summary>
        public void Rendered(IReadOnlyList<LiveSample> ring)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            RenderedNewestUtc = ring.Count == 0 ? null : ring[^1].ServerUtc;
        }

        /// <summary>
        /// Row K1: pins the sample nearest the time at <paramref name="fraction"/> of the last rendered window (0 = its left
        /// edge, 1 = its right edge). Ignored (false) when the fraction is not in 0..1 (NaN and infinities included: a
        /// JSInvokable can be called by any client in server mode), the ring is empty, or nothing was rendered yet.
        /// </summary>
        public bool Pin(IReadOnlyList<LiveSample> ring, double fraction)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (!(fraction >= 0 && fraction <= 1) || ring.Count == 0 || RenderedNewestUtc is not { } newest) return false;
            var at = LiveTimeAxis.At(fraction, newest);   // C3-H4: the inverse of the one x map
            LiveSample? best = null;
            var bestGap = TimeSpan.MaxValue;
            foreach (var s in ring)
            {
                if (s.ServerUtc is not { } t) continue;
                var gap = t > at ? t - at : at - t;
                if (gap < bestGap) { bestGap = gap; best = s; }
            }
            if (best == null) return false;
            PinnedUtc = best.ServerUtc;
            _moved = false;
            return true;
        }

        /// <summary>
        /// Row K2: one ring sample left (<paramref name="direction"/> below 0) or right. From Live, left pins the sample
        /// before the newest and right pins the newest. At the oldest or the newest it stays (and stays pinned: only
        /// <see cref="Reset"/> returns to Live).
        /// </summary>
        public void Step(IReadOnlyList<LiveSample> ring, int direction)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (ring.Count == 0 || direction == 0) return;
            int index;
            if (PinnedUtc == null) index = direction < 0 ? Math.Max(0, ring.Count - 2) : ring.Count - 1;
            else
            {
                index = IndexOf(ring, Resolve(ring).Sample);
                if (index < 0) return;
                index = Math.Clamp(index + Math.Sign(direction), 0, ring.Count - 1);
            }
            PinnedUtc = ring[index].ServerUtc;
            _moved = false;
        }

        /// <summary>
        /// The pinned sample, or (null, false) when Live. Row K3: a pinned sample the ring no longer holds moves the cursor to
        /// the oldest kept sample, and <c>MovedToOldest</c> stays true until the next pin, step or reset. Row K4: a new sample
        /// does not move a cursor whose sample is still kept.
        /// </summary>
        public (LiveSample? Sample, bool MovedToOldest) Resolve(IReadOnlyList<LiveSample> ring)
        {
            if (ring == null) throw new ArgumentNullException(nameof(ring));
            if (PinnedUtc is not { } pinned || ring.Count == 0) return (null, false);
            foreach (var s in ring)
                if (s.ServerUtc == pinned) return (s, _moved);
            PinnedUtc = ring[0].ServerUtc;
            _moved = true;
            return (ring[0], true);
        }

        /// <summary>Back to Live (the End key, the Live button, and row K5: a server change).</summary>
        public void Reset()
        {
            PinnedUtc = null;
            _moved = false;
        }

        private static int IndexOf(IReadOnlyList<LiveSample> ring, LiveSample? sample)
        {
            if (sample == null) return -1;
            for (int i = 0; i < ring.Count; i++) if (ReferenceEquals(ring[i], sample)) return i;
            return -1;
        }
    }
}
