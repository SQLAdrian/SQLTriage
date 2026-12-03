/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// THE ONE ORDER the Live Sessions page shows sessions in (lane live-pain-now, A2, 2026-09-27):
    /// head blockers first, then blocked sessions, then sleeping sessions holding an open transaction
    /// (oldest transaction first), then sessions with a running request (longest elapsed first), then the
    /// rest (most CPU + logical reads + writes first). Inside every group, most sessions blocked in the
    /// whole chain first (<see cref="SessionInfo.ChainBlockedCount"/>, the N the badge shows), then most
    /// blocked directly (<see cref="SessionInfo.BlockedCount"/>). SPID breaks ties.
    ///
    /// <para>The page used to re-sort by CPU + reads + writes after the SQL ORDER BY, so a sleeping head
    /// blocker sorted 11th of 15 (PROVED 2026-09-27, REV section 1). <c>Pages/Sessions.razor</c> sorts
    /// with <see cref="Comparer"/>. The SQL ORDER BY in <c>SessionDataService.BuildLiveSessionsQuery</c>
    /// has the same groups but ranks inside them by the DIRECT count (the chain needs recursion), so
    /// its <c>TOP</c> (the page passes its display cap, 500 unless the user changes it) keeps the first rows by
    /// direct count: on a server with more head or blocked rows than that cap, the kept set can differ from the
    /// page's first ranks. Pinned by SessionTriageOrderTests.</para>
    /// </summary>
    public static class SessionTriageOrder
    {
        /// <summary>0 head blocker, 1 blocked, 2 idle in open transaction, 3 running a request, 4 the rest.</summary>
        public static int Group(SessionInfo s)
        {
            if (s.IsHeadBlocker) return 0;
            if (s.BlockingSessionId > 0) return 1;
            if (s.IsIdleInTransaction) return 2;
            if (s.RequestStatus != null) return 3;
            return 4;
        }

        public static IComparer<SessionInfo> Comparer { get; } = Comparer<SessionInfo>.Create(Compare);

        public static int Compare(SessionInfo? a, SessionInfo? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return 1;
            if (b is null) return -1;

            var c = Group(a).CompareTo(Group(b));
            if (c != 0) return c;

            // Chain first, direct as the tie-break (ruled 2026-09-29, lane blocking-tree-chain-count). Pinned by
            // SessionTriageOrderTests.Head_blockers_rank_by_the_whole_chain_first_and_direct_victims_break_ties and
            // SessionTriageOrderTests.Blocked_sessions_that_block_others_rank_by_the_whole_chain_first_too.
            c = b.ChainBlockedCount.CompareTo(a.ChainBlockedCount);
            if (c != 0) return c;

            c = b.BlockedCount.CompareTo(a.BlockedCount);
            if (c != 0) return c;

            // Oldest transaction first; a session with no open transaction sorts after one that has one.
            if (a.TranAgeSec.HasValue != b.TranAgeSec.HasValue) return a.TranAgeSec.HasValue ? -1 : 1;
            if (a.TranAgeSec.HasValue)
            {
                c = b.TranAgeSec!.Value.CompareTo(a.TranAgeSec.Value);
                if (c != 0) return c;
            }

            c = b.TotalElapsedTime.CompareTo(a.TotalElapsedTime);
            if (c != 0) return c;

            c = (b.CpuTime + b.LogicalReads + b.Writes).CompareTo(a.CpuTime + a.LogicalReads + a.Writes);
            if (c != 0) return c;

            return a.SPID.CompareTo(b.SPID);
        }

        public static List<SessionInfo> Sort(IEnumerable<SessionInfo> sessions) =>
            sessions.OrderBy(s => s, Comparer).ToList();

        /// <summary>
        /// A session age for a label: "45 s", "12 min", "3.5 h"; "an unknown time" for null. THE one age formatter of the Live
        /// Pinned by SessionTriageOrderTests.PR_AGE_FormatAge_is_culture_invariant.
        /// </summary>
        public static string FormatAge(int? seconds)
        {
            if (seconds is null) return "an unknown time";
            var s = Math.Max(0, seconds.Value);
            if (s < 120) return s.ToString(CultureInfo.InvariantCulture) + " s";
            if (s < 7200) return (s / 60).ToString(CultureInfo.InvariantCulture) + " min";
            return (s / 3600.0).ToString("N1", CultureInfo.InvariantCulture) + " h";
        }
    }
}
