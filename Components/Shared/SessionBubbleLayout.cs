/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// The Live Sessions bubble chart's layout maths, moved out of <c>SessionBubbleView.razor</c> so it can be
    /// tested without a renderer (lane live-pain-now, A4, 2026-09-27). Pure: same input, same output.
    ///
    /// <para>INV-S1: no consumer of a session list fails on a repeated SPID. The source query returns one row
    /// per session (<c>SessionDataService.BuildLiveSessionsQuery</c>); this is the defence behind it.
    /// <see cref="Compute"/> dedupes FIRST (<see cref="Dedupe"/>), because the collision pass keys a dictionary
    /// on SPID and threw <c>ArgumentException</c> on a MARS session's second row (PROVED on OLD2017 and
    /// NEW2022, REV section 1). Pinned by SessionBubbleLayoutTests, including a mutation that removes the
    /// dedupe and must go RED.</para>
    /// </summary>
    public static class SessionBubbleLayout
    {
        public const int SvgWidth = 1200;
        public const int SvgHeight = 700;
        public const double MarginLeft = 60;
        public const double MarginRight = 30;
        public const double MarginTop = 30;
        public const double MarginBottom = 50;

        public static double ChartWidth => SvgWidth - MarginLeft - MarginRight;
        public static double ChartHeight => SvgHeight - MarginTop - MarginBottom;

        /// <summary>The computed layout. Every collection is keyed or listed once per SPID.</summary>
        public sealed class Layout
        {
            /// <summary>The sessions to draw: one per SPID, in first-seen order.</summary>
            public List<SessionInfo> Sessions { get; } = new();
            public Dictionary<int, (double x, double y)> Positions { get; } = new();
            public Dictionary<int, (double x, double y)> BlockerPositions { get; } = new();
            public Dictionary<int, SessionInfo> BlockersForLines { get; } = new();
            public List<(int blockerSpid, int blockedSpid)> BlockingPairs { get; } = new();
        }

        /// <summary>
        /// One row per SPID, in first-seen order. When a SPID repeats, the kept row is the one with a
        /// blocked request, else the one with the longest elapsed time; on a tie the first row stays.
        /// </summary>
        public static List<SessionInfo> Dedupe(IEnumerable<SessionInfo>? input)
        {
            var result = new List<SessionInfo>();
            if (input == null) return result;

            var indexBySpid = new Dictionary<int, int>();
            foreach (var s in input)
            {
                if (s == null) continue;
                if (!indexBySpid.TryGetValue(s.SPID, out var at))
                {
                    indexBySpid[s.SPID] = result.Count;
                    result.Add(s);
                    continue;
                }

                if (Better(s, result[at])) result[at] = s;
            }
            return result;
        }

        private static bool Better(SessionInfo candidate, SessionInfo kept)
        {
            var candidateBlocked = candidate.BlockingSessionId > 0;
            var keptBlocked = kept.BlockingSessionId > 0;
            if (candidateBlocked != keptBlocked) return candidateBlocked;
            return candidate.TotalElapsedTime > kept.TotalElapsedTime;
        }

        /// <summary>Positions every bubble. Unchanged maths from the component, for unique SPIDs.</summary>
        public static Layout Compute(IEnumerable<SessionInfo>? input)
        {
            var layout = new Layout();
            var sessions = Dedupe(input);
            if (sessions.Count == 0) return layout;
            layout.Sessions.AddRange(sessions);

            var positions = layout.Positions;

            // First pass: identify all sessions that are blocked (have a blocker)
            var blockedSessions = sessions.Where(s => s.BlockingSessionId > 0).ToList();

            // Record blocking pairs for banner display
            foreach (var s in blockedSessions)
                layout.BlockingPairs.Add((s.BlockingSessionId, s.SPID));

            // Collect all blocker SPIDs that we need to include for blocking lines
            var requiredBlockerSpids = new HashSet<int>(blockedSessions.Select(s => s.BlockingSessionId));

            // Log scale for X (Logical Reads + Writes) and Y (CPU Time), sessions AND their blockers.
            foreach (var session in sessions)
            {
                var x = LogX(session.LogicalReads + session.Writes);
                var y = LogY(session.CpuTime);
                positions[session.SPID] = (x, y);

                if (requiredBlockerSpids.Contains(session.SPID))
                    layout.BlockerPositions[session.SPID] = (x, y);
            }

            // Blockers that are not in the list get a placeholder beside the session they block.
            foreach (var blocked in blockedSessions)
            {
                var blockerSpid = blocked.BlockingSessionId;
                if (!positions.ContainsKey(blockerSpid))
                {
                    var blockedPos = LogX(blocked.LogicalReads + blocked.Writes);
                    var blockedY = LogY(blocked.CpuTime);
                    positions[blockerSpid] = (blockedPos + 30, blockedY + 30);

                    layout.BlockersForLines[blockerSpid] = new SessionInfo
                    {
                        SPID = blockerSpid,
                        BlockingSessionId = 0,
                        LogicalReads = blocked.LogicalReads,
                        Writes = blocked.Writes,
                        CpuTime = blocked.CpuTime
                    };
                }
            }

            // Deterministic radial jitter (golden angle, keyed on SPID) so coincident bubbles cluster.
            foreach (var session in sessions)
            {
                var r = Radius(session);
                var angle = (session.SPID * 137.508) % 360.0;
                var jitter = r * 0.5;
                if (positions.TryGetValue(session.SPID, out var pos))
                {
                    positions[session.SPID] = (
                        pos.x + Math.Cos(angle * Math.PI / 180.0) * jitter,
                        pos.y + Math.Sin(angle * Math.PI / 180.0) * jitter
                    );
                }
            }

            ResolveCollisions(sessions, layout);
            return layout;
        }

        /// <summary>
        /// Iteratively pushes overlapping bubbles apart (simple relaxation, 50 passes at most), keeping each
        /// bubble inside the chart. Keys a dictionary on SPID: the input MUST be deduped (see <see cref="Compute"/>).
        /// </summary>
        private static void ResolveCollisions(List<SessionInfo> sessions, Layout layout)
        {
            var positions = layout.Positions;
            var radii = sessions.ToDictionary(s => s.SPID, s => Radius(s));

            for (int iteration = 0; iteration < 50; iteration++)
            {
                bool hasCollision = false;

                for (int i = 0; i < sessions.Count; i++)
                {
                    for (int j = i + 1; j < sessions.Count; j++)
                    {
                        var s1 = sessions[i];
                        var s2 = sessions[j];

                        if (!positions.TryGetValue(s1.SPID, out var pos1) ||
                            !positions.TryGetValue(s2.SPID, out var pos2))
                            continue;

                        var r1 = radii[s1.SPID];
                        var r2 = radii[s2.SPID];
                        var minDist = r1 + r2 + 3 + (r1 + r2) * 0.02; // Base buffer + 2% of combined radii

                        var dx = pos2.x - pos1.x;
                        var dy = pos2.y - pos1.y;
                        var dist = Math.Sqrt(dx * dx + dy * dy);

                        if (dist < minDist && dist > 0)
                        {
                            hasCollision = true;
                            var overlap = minDist - dist;
                            var nx = dx / dist;
                            var ny = dy / dist;

                            var moveX = nx * overlap * 0.5;
                            var moveY = ny * overlap * 0.5;

                            var newPos1X = pos1.x - moveX;
                            var newPos1Y = pos1.y - moveY;
                            var newPos2X = pos2.x + moveX;
                            var newPos2Y = pos2.y + moveY;

                            // Clamp each bubble to its own radius so none are clipped at the chart edge
                            var pad1 = radii[s1.SPID] + 4;
                            var pad2 = radii[s2.SPID] + 4;
                            newPos1X = Math.Clamp(newPos1X, MarginLeft + pad1, SvgWidth - MarginRight - pad1);
                            newPos1Y = Math.Clamp(newPos1Y, MarginTop + pad1, SvgHeight - MarginBottom - pad1);
                            newPos2X = Math.Clamp(newPos2X, MarginLeft + pad2, SvgWidth - MarginRight - pad2);
                            newPos2Y = Math.Clamp(newPos2Y, MarginTop + pad2, SvgHeight - MarginBottom - pad2);

                            positions[s1.SPID] = (newPos1X, newPos1Y);
                            positions[s2.SPID] = (newPos2X, newPos2Y);

                            if (layout.BlockerPositions.ContainsKey(s1.SPID))
                                layout.BlockerPositions[s1.SPID] = (newPos1X, newPos1Y);
                            if (layout.BlockerPositions.ContainsKey(s2.SPID))
                                layout.BlockerPositions[s2.SPID] = (newPos2X, newPos2Y);
                        }
                    }
                }

                if (!hasCollision) break;
            }
        }

        public static double LogX(long value)
        {
            // Log scale: 10^-2 (0.01) to 10^4 - zero-IO sessions land at the left edge (0.01)
            var logValue = Math.Log10(Math.Max(0.01, value));
            var normalized = Math.Clamp((logValue + 2) / 6.0, 0, 1); // 10^-2..10^4 span = 6 decades
            return MarginLeft + normalized * ChartWidth;
        }

        public static double LogY(long value)
        {
            // Log scale: 10^-2 (0.01) to 10^4 - zero-CPU sessions land at the bottom edge
            var logValue = Math.Log10(Math.Max(0.01, value));
            var normalized = Math.Clamp((logValue + 2) / 6.0, 0, 1);
            return MarginTop + (1 - normalized) * ChartHeight; // Y is inverted
        }

        public static double Radius(SessionInfo session)
        {
            // Scale bubble size based on ActivityScore
            var score = session.ActivityScore;
            var logScore = Math.Log10(Math.Max(1, score));
            var normalized = (logScore - 1) / 4; // Range from 10^1 to 10^5
            return 12 + normalized * 20; // Min 12, max 32
        }
    }
}
