/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SQLTriage.Components.Shared;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// INV-S1 (lane live-pain-now, 2026-09-27): no consumer of a session list fails on a repeated SPID.
/// <see cref="SessionBubbleLayout"/> is the bubble chart's layout maths, moved out of
/// <c>SessionBubbleView.razor</c>, whose collision pass threw <c>ArgumentException</c> on a MARS session's
/// second row (PROVED on OLD2017 and NEW2022, REV section 1). Declared mutation: removing the dedupe in
/// <see cref="SessionBubbleLayout.Compute"/> restores the throwing ToDictionary path and turns this class RED.
///
/// <para>The layout test compares against <see cref="LegacyLayout"/>, a VERBATIM copy of the component's
/// maths at 40c2026 (OnParametersSet + ResolveCollisions + GetLogX/GetLogY/GetRadius), so "unchanged for
/// unique SPIDs" is measured, not asserted from memory.</para>
/// </summary>
public sealed class SessionBubbleLayoutTests
{
    private static SessionInfo S(int spid, long cpu = 0, long reads = 0, long writes = 0, int blockedBy = 0, long elapsed = 0, string? status = null) =>
        new()
        {
            SPID = spid, CpuTime = cpu, LogicalReads = reads, Writes = writes,
            BlockingSessionId = blockedBy, TotalElapsedTime = elapsed, RequestStatus = status,
            SessionStatus = status == null ? "sleeping" : "running",
        };

    [Fact]
    public void Duplicate_spids_do_not_throw_and_each_spid_is_laid_out_once()
    {
        // The MARS shape: session 67 has two requests, so the source list repeats it.
        var sessions = new List<SessionInfo>
        {
            S(51, cpu: 10, reads: 100), S(67, cpu: 500, reads: 9000, elapsed: 800, status: "running"),
            S(67, cpu: 500, reads: 9000, elapsed: 1200, status: "suspended"), S(70, cpu: 3, reads: 5),
        };

        var act = () => SessionBubbleLayout.Compute(sessions);

        var layout = act.Should().NotThrow().Subject;
        layout.Sessions.Select(s => s.SPID).Should().Equal(51, 67, 70);
        layout.Positions.Keys.Should().BeEquivalentTo(new[] { 51, 67, 70 });
    }

    [Fact]
    public void The_old_maths_really_did_throw_on_that_list()
    {
        // Control: without this, the test above could pass on data that never reached the bug.
        var sessions = new List<SessionInfo> { S(51), S(67, elapsed: 1), S(67, elapsed: 2) };
        var act = () => LegacyLayout.Compute(sessions);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Dedupe_keeps_the_row_with_a_blocked_request_first()
    {
        var running = S(67, elapsed: 9000, status: "running");
        var blocked = S(67, elapsed: 10, blockedBy: 55, status: "suspended");

        SessionBubbleLayout.Dedupe(new[] { running, blocked }).Single().Should().BeSameAs(blocked);
        SessionBubbleLayout.Dedupe(new[] { blocked, running }).Single().Should().BeSameAs(blocked);
    }

    [Fact]
    public void Dedupe_otherwise_keeps_the_longest_elapsed_and_on_a_tie_the_first()
    {
        var shortOne = S(67, elapsed: 100, status: "running");
        var longOne = S(67, elapsed: 900, status: "running");
        SessionBubbleLayout.Dedupe(new[] { shortOne, longOne }).Single().Should().BeSameAs(longOne);
        SessionBubbleLayout.Dedupe(new[] { longOne, shortOne }).Single().Should().BeSameAs(longOne);

        var first = S(67, elapsed: 5);
        var second = S(67, elapsed: 5);
        SessionBubbleLayout.Dedupe(new[] { first, second }).Single().Should().BeSameAs(first);
    }

    [Fact]
    public void Dedupe_keeps_first_seen_order_and_tolerates_null_input()
    {
        SessionBubbleLayout.Dedupe(null).Should().BeEmpty();
        SessionBubbleLayout.Dedupe(new[] { S(9), S(3), S(9), S(1), S(3) }).Select(s => s.SPID).Should().Equal(9, 3, 1);
        SessionBubbleLayout.Compute(null).Sessions.Should().BeEmpty();
        SessionBubbleLayout.Compute(new List<SessionInfo>()).Positions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(12, 20260927)]
    [InlineData(40, 51)]
    public void Layout_of_unique_sessions_is_unchanged_from_the_old_maths(int count, int seed)
    {
        var rng = new Random(seed);
        var spids = Enumerable.Range(0, count * 3).Select(_ => rng.Next(51, 400)).Distinct().Take(count).ToList();
        var sessions = spids.Select(spid => S(
            spid,
            cpu: rng.Next(0, 4) == 0 ? 0 : (long)Math.Pow(10, rng.NextDouble() * 5),
            reads: rng.Next(0, 4) == 0 ? 0 : (long)Math.Pow(10, rng.NextDouble() * 6),
            writes: rng.Next(0, 3) == 0 ? 0 : rng.Next(0, 5000),
            elapsed: rng.Next(0, 10000),
            status: rng.Next(0, 2) == 0 ? null : "running")).ToList();

        // Blocking: one blocked by a listed session, one blocked by a session NOT in the list (placeholder path).
        if (sessions.Count >= 3)
        {
            sessions[1].BlockingSessionId = sessions[0].SPID;
            sessions[2].BlockingSessionId = 999;
        }

        var expected = LegacyLayout.Compute(sessions);
        var actual = SessionBubbleLayout.Compute(sessions);

        actual.Sessions.Should().Equal(sessions);
        actual.Positions.Should().BeEquivalentTo(expected.Positions);
        actual.BlockerPositions.Should().BeEquivalentTo(expected.BlockerPositions);
        actual.BlockingPairs.Should().Equal(expected.BlockingPairs);
        actual.BlockersForLines.Keys.Should().BeEquivalentTo(expected.BlockersForLines.Keys);
        foreach (var kv in expected.Positions)
            actual.Positions[kv.Key].Should().Be(kv.Value, "position of SPID {0} must be bit-identical", kv.Key);
    }

    /// <summary>
    /// VERBATIM copy of SessionBubbleView.razor's layout maths at 40c2026 (lines 173-271, 317-393, 484-519),
    /// with the component's fields turned into locals. Test oracle only: do not "fix" it.
    /// </summary>
    private static class LegacyLayout
    {
        private const int SvgWidth = 1200;
        private const int SvgHeight = 700;
        private const double MarginLeft = 60;
        private const double MarginRight = 30;
        private const double MarginTop = 30;
        private const double MarginBottom = 50;
        private static double ChartWidth => SvgWidth - MarginLeft - MarginRight;
        private static double ChartHeight => SvgHeight - MarginTop - MarginBottom;

        public sealed class Result
        {
            public Dictionary<int, (double x, double y)> Positions = new();
            public Dictionary<int, (double x, double y)> BlockerPositions = new();
            public Dictionary<int, SessionInfo> BlockersForLines = new();
            public List<(int blockerSpid, int blockedSpid)> BlockingPairs = new();
        }

        public static Result Compute(List<SessionInfo> Sessions)
        {
            var r0 = new Result();
            var _positionCache = r0.Positions;
            var _blockingPairs = r0.BlockingPairs;
            var _blockerPositions = r0.BlockerPositions;
            var _blockersForLines = r0.BlockersForLines;

            var blockedSessions = Sessions.Where(s => s.BlockingSessionId > 0).ToList();
            foreach (var s in blockedSessions)
                _blockingPairs.Add((s.BlockingSessionId, s.SPID));
            var requiredBlockerSpids = new HashSet<int>(blockedSessions.Select(s => s.BlockingSessionId));
            foreach (var session in Sessions)
            {
                var x = GetLogX(session.LogicalReads + session.Writes);
                var y = GetLogY(session.CpuTime);
                _positionCache[session.SPID] = (x, y);
                if (requiredBlockerSpids.Contains(session.SPID))
                    _blockerPositions[session.SPID] = (x, y);
            }
            foreach (var blocked in blockedSessions)
            {
                var blockerSpid = blocked.BlockingSessionId;
                if (!_positionCache.ContainsKey(blockerSpid))
                {
                    var blockedPos = GetLogX(blocked.LogicalReads + blocked.Writes);
                    var blockedY = GetLogY(blocked.CpuTime);
                    _positionCache[blockerSpid] = (blockedPos + 30, blockedY + 30);
                    _blockersForLines[blockerSpid] = new SessionInfo
                    {
                        SPID = blockerSpid, BlockingSessionId = 0, LogicalReads = blocked.LogicalReads,
                        Writes = blocked.Writes, CpuTime = blocked.CpuTime
                    };
                }
            }
            foreach (var session in Sessions)
            {
                var r = GetRadius(session);
                var angle = (session.SPID * 137.508) % 360.0;
                var jitter = r * 0.5;
                if (_positionCache.TryGetValue(session.SPID, out var pos))
                {
                    _positionCache[session.SPID] = (
                        pos.x + Math.Cos(angle * Math.PI / 180.0) * jitter,
                        pos.y + Math.Sin(angle * Math.PI / 180.0) * jitter);
                }
            }

            // ResolveCollisions()
            var sessions = Sessions?.ToList();
            if (sessions == null || sessions.Count == 0) return r0;
            var radii = sessions.ToDictionary(s => s.SPID, s => GetRadius(s));
            for (int iteration = 0; iteration < 50; iteration++)
            {
                bool hasCollision = false;
                for (int i = 0; i < sessions.Count; i++)
                {
                    for (int j = i + 1; j < sessions.Count; j++)
                    {
                        var s1 = sessions[i];
                        var s2 = sessions[j];
                        if (!_positionCache.TryGetValue(s1.SPID, out var pos1) ||
                            !_positionCache.TryGetValue(s2.SPID, out var pos2))
                            continue;
                        var r1 = radii[s1.SPID];
                        var r2 = radii[s2.SPID];
                        var minDist = r1 + r2 + 3 + (r1 + r2) * 0.02;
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
                            var pad1 = radii[s1.SPID] + 4;
                            var pad2 = radii[s2.SPID] + 4;
                            newPos1X = Math.Clamp(newPos1X, MarginLeft + pad1, SvgWidth - MarginRight - pad1);
                            newPos1Y = Math.Clamp(newPos1Y, MarginTop + pad1, SvgHeight - MarginBottom - pad1);
                            newPos2X = Math.Clamp(newPos2X, MarginLeft + pad2, SvgWidth - MarginRight - pad2);
                            newPos2Y = Math.Clamp(newPos2Y, MarginTop + pad2, SvgHeight - MarginBottom - pad2);
                            _positionCache[s1.SPID] = (newPos1X, newPos1Y);
                            _positionCache[s2.SPID] = (newPos2X, newPos2Y);
                            if (_blockerPositions.ContainsKey(s1.SPID))
                                _blockerPositions[s1.SPID] = (newPos1X, newPos1Y);
                            if (_blockerPositions.ContainsKey(s2.SPID))
                                _blockerPositions[s2.SPID] = (newPos2X, newPos2Y);
                        }
                    }
                }
                if (!hasCollision) break;
            }
            return r0;
        }

        private static double GetLogX(long value)
        {
            var logValue = Math.Log10(Math.Max(0.01, value));
            var normalized = Math.Clamp((logValue + 2) / 6.0, 0, 1);
            return MarginLeft + normalized * ChartWidth;
        }

        private static double GetLogY(long value)
        {
            var logValue = Math.Log10(Math.Max(0.01, value));
            var normalized = Math.Clamp((logValue + 2) / 6.0, 0, 1);
            return MarginTop + (1 - normalized) * ChartHeight;
        }

        private static double GetRadius(SessionInfo session)
        {
            var score = session.ActivityScore;
            var logScore = Math.Log10(Math.Max(1, score));
            var normalized = (logScore - 1) / 4;
            return 12 + normalized * 20;
        }
    }
}
