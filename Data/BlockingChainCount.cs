/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// THE ONE MEANING of "blocks N sessions" (lane live-pain-now, fix round 2 C3, 2026-09-28): N is every session
    /// in the chain beneath the head, and when the head's DIRECT victims are fewer, the phrase says so, e.g.
    /// "2 sessions (1 directly)". Before this, the same chain 60 -> 63 -> 114 read "blocks 1 session" on the Live
    /// Sessions badge (direct victims, from SQL) and "blocks 2 sessions" on "What hurts now" (whole chain) (PROVED in
    /// the orchestrator's demo: meta evidence/live-pain-now-2026-09-27/orchestrator/final-sessions-blocking.txt and
    /// final-live-blocking.txt).
    ///
    /// <para><b>Invariant (INV-1):</b> every C#/Razor surface that SAYS how many sessions a head blocker blocks calls
    /// <see cref="Sessions"/> with the counts from <see cref="Beneath"/> and <see cref="Direct"/>: the Live Sessions
    /// badge (<c>Pages/Sessions.razor</c>), the session detail panel (<c>Components/Shared/SessionDetailPanel.razor</c>,
    /// both through <see cref="Annotate"/> and <see cref="SessionInfo.ChainBlockedCount"/>),
    /// <c>PainNowAnalyzer</c>'s blocking item, and the live.blocking panel's head row
    /// (<c>Components/Shared/BlockingTreeViewer.razor</c>, lane blocking-tree-chain-count, 2026-09-29: its rows are the
    /// edges, SPIDs parsed with <c>int.TryParse</c>; its summary adds up each head's N), and the blocking alerts' subject
    /// sentence (<c>Data/Services/AlertSubjectResolver.cs</c>, <c>WorstHead</c> and <c>BlockingSentence</c>, lane
    /// findings-name-the-object 2026-10-14: "Head blocker SPID 86 (db) blocks 7 sessions (1 directly)"; pinned by
    /// AlertSubjectResolverTextTests). The same N ranks head blockers
    /// on Live Sessions (<see cref="SessionTriageOrder"/>, the direct count breaks ties) and is the Live Sessions CSV
    /// column <c>BlockedInChain</c> (<c>BlockedCount</c> stays the direct count). Pinned by BlockingChainCountTests
    /// (behaviour on a 3-level chain, and CHARACTER tripwires over the three Razor sites and the CSV; a tripwire is not
    /// the guarantee) and BlockingTreeViewerCountRenderTests (the tree, rendered, including a repeated waiter row).</para>
    ///
    /// <para><b>Recorded SQL exception, out of scope:</b> the <c>pmh.blocking_chains</c> panel's "Sessions Blocked" is
    /// Darling Data's vendored view <c>report.blocking_chain_analysis</c>
    /// (<c>Deploy/PerformanceMonitor_db/install/47_create_reporting_views.sql</c>, <c>blocked_session_count</c>): it
    /// counts the waiting tasks a session blocks DIRECTLY, the view sets its severity from that count and the panel
    /// orders by it. Changing it needs a vendored view change or a shipped panel change.</para>
    /// </summary>
    public static class BlockingChainCount
    {
        /// <summary>
        /// Every session beneath <paramref name="head"/>: its direct victims, their victims, and so on. Distinct;
        /// never the head itself (a cycle back to it is not counted); a self-edge is ignored.
        /// </summary>
        public static HashSet<int> Beneath(int head, IEnumerable<(int Blocked, int Blocker)> edges)
        {
            var children = edges.Where(e => e.Blocked != e.Blocker)
                .GroupBy(e => e.Blocker)
                .ToDictionary(g => g.Key, g => g.Select(e => e.Blocked).Distinct().ToList());
            var seen = new HashSet<int>();
            var queue = new Queue<int>();
            queue.Enqueue(head);
            while (queue.Count > 0)
            {
                if (!children.TryGetValue(queue.Dequeue(), out var kids)) continue;
                foreach (var k in kids)
                    if (k != head && seen.Add(k)) queue.Enqueue(k);
            }
            return seen;
        }

        /// <summary>The distinct sessions <paramref name="head"/> blocks directly.</summary>
        public static int Direct(int head, IEnumerable<(int Blocked, int Blocker)> edges) =>
            edges.Where(e => e.Blocker == head && e.Blocked != head).Select(e => e.Blocked).Distinct().Count();

        /// <summary>"1 session", "3 sessions", or "2 sessions (1 directly)" when the direct count differs.</summary>
        public static string Sessions(int total, int direct)
        {
            var text = total == 1 ? "1 session" : $"{total.ToString(CultureInfo.InvariantCulture)} sessions";
            return direct != total ? $"{text} ({direct.ToString(CultureInfo.InvariantCulture)} directly)" : text;
        }

        /// <summary>
        /// Sets <see cref="SessionInfo.ChainBlockedCount"/> on every session of one Live Sessions read, from the
        /// <see cref="SessionInfo.BlockingSessionId"/> edges of that same read. <see cref="SessionInfo.BlockedCount"/>
        /// (direct victims) comes from SQL over ALL requests, while the edges here are the rows the read kept, so a
        /// filtered or TOP-limited read can hold fewer: the chain count is never reported below the direct one.
        /// </summary>
        public static void Annotate(IList<SessionInfo> sessions)
        {
            if (sessions == null) throw new ArgumentNullException(nameof(sessions));
            var edges = sessions.Where(s => s.BlockingSessionId > 0 && s.BlockingSessionId != s.SPID)
                .Select(s => (Blocked: s.SPID, Blocker: s.BlockingSessionId)).ToList();
            foreach (var s in sessions)
                s.ChainBlockedCount = Math.Max(Beneath(s.SPID, edges).Count, s.BlockedCount);
        }
    }
}
