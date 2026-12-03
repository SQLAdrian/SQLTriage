/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// One meaning of "blocks N sessions" (lane live-pain-now, fix round 2 C3, 2026-09-28): N is every session in the
    /// chain beneath the head, with "(M directly)" when the direct victims are fewer. The orchestrator's demo showed
    /// the SAME chain 60 -> 63 -> 114 as "blocks 1 session" on the Live Sessions badge and "blocks 2 sessions" on
    /// "What hurts now". Ungated: BlockingChainCount, SessionInfo and PainNowAnalyzer compile in both profiles.
    /// </summary>
    public sealed class BlockingChainCountTests
    {
        private static readonly (int Blocked, int Blocker)[] Demo = { (63, 60), (114, 63) };

        private static SessionInfo Session(int spid, int blockedBy = 0, int directVictims = 0) => new()
        {
            SPID = spid, BlockingSessionId = blockedBy, BlockedCount = directVictims,
            IsHeadBlocker = directVictims > 0 && blockedBy == 0,
        };

        [Fact]
        public void A_three_level_chain_counts_every_session_beneath_the_head_and_says_how_many_directly()
        {
            BlockingChainCount.Beneath(60, Demo).Should().BeEquivalentTo(new[] { 63, 114 });
            BlockingChainCount.Direct(60, Demo).Should().Be(1);
            BlockingChainCount.Sessions(2, 1).Should().Be("2 sessions (1 directly)");
            BlockingChainCount.Beneath(63, Demo).Should().BeEquivalentTo(new[] { 114 });
            BlockingChainCount.Sessions(1, 1).Should().Be("1 session");
            BlockingChainCount.Sessions(3, 3).Should().Be("3 sessions");
        }

        [Fact]
        public void A_cycle_or_a_self_edge_never_counts_the_head()
        {
            var edges = new[] { (63, 60), (60, 63), (70, 70) };
            BlockingChainCount.Beneath(60, edges).Should().BeEquivalentTo(new[] { 63 });
            BlockingChainCount.Direct(70, edges).Should().Be(0);
        }

        /// <summary>The Live Sessions read (the badge's and the detail panel's source) gets the chain count, not the direct one.</summary>
        [Fact]
        public void The_sessions_read_annotates_the_whole_chain_on_the_head()
        {
            var sessions = new List<SessionInfo> { Session(60, directVictims: 1), Session(63, 60, 1), Session(114, 63), Session(99) };
            BlockingChainCount.Annotate(sessions);
            sessions.Single(s => s.SPID == 60).ChainBlockedCount.Should().Be(2);
            sessions.Single(s => s.SPID == 63).ChainBlockedCount.Should().Be(1);
            sessions.Single(s => s.SPID == 114).ChainBlockedCount.Should().Be(0);
            sessions.Single(s => s.SPID == 99).ChainBlockedCount.Should().Be(0);
            var head = sessions.Single(s => s.SPID == 60);
            BlockingChainCount.Sessions(head.ChainBlockedCount, head.BlockedCount).Should().Be("2 sessions (1 directly)");
        }

        [Fact]
        public void A_filtered_read_never_reports_the_chain_below_the_direct_count_from_SQL()
        {
            // SQL counted 3 direct victims over ALL requests; the read kept only one of them.
            var sessions = new List<SessionInfo> { Session(60, directVictims: 3), Session(63, 60) };
            BlockingChainCount.Annotate(sessions);
            sessions[0].ChainBlockedCount.Should().Be(3);
        }

        /// <summary>The "What hurts now" item says the same thing as the badge for the same chain.</summary>
        [Fact]
        public void What_hurts_now_says_the_same_count_for_the_demo_chain()
        {
            var at = new DateTime(2026, 9, 28, 11, 31, 22, DateTimeKind.Utc);
            var snapshot = new PainNowSnapshot
            {
                Server = @".\AG2", SampledUtc = at, HadrEnabled = false, Workers = new WorkerRow(0, 22, 0), Tempdb = new TempdbRow(0),
                Blocked = new List<BlockedTaskRow> { new(63, 60, 12_000, "LCK_M_U"), new(114, 63, 9_000, "LCK_M_X") },
            };
            var item = PainNowAnalyzer.Analyze(null, snapshot).Items.Single(i => i.Signal == PainSignal.Blocking);
            item.Title.Should().Be("SPID 60 blocks 2 sessions (1 directly)");
            item.Value.Should().Be("2 blocked, longest 12 s");
        }

        /// <summary>
        /// CHARACTER TRIPWIRE, not the guarantee (CLAUDE.md generation rule 2): it scans the three Razor sites' text for
        /// the shared call. The guarantee is the behaviour tests above over the one helper the sites call, and, for the
        /// live.blocking tree, BlockingTreeViewerCountRenderTests (lane blocking-tree-chain-count, 2026-09-29).
        /// </summary>
        [Theory]
        [InlineData("Pages/Sessions.razor", "blocks @SQLTriage.Data.BlockingChainCount.Sessions(s.ChainBlockedCount, s.BlockedCount)")]
        [InlineData("Components/Shared/SessionDetailPanel.razor", "Blocks @SQLTriage.Data.BlockingChainCount.Sessions(Session.ChainBlockedCount, Session.BlockedCount)")]
        [InlineData("Components/Shared/BlockingTreeViewer.razor", "blocking @SQLTriage.Data.BlockingChainCount.Sessions(chain.TotalBlocked, chain.DirectBlocked)")]
        public void Each_razor_site_says_blocks_N_through_the_one_helper(string relative, string expected)
        {
            var text = ReadRepoFile(relative);
            text.Should().Contain(expected);
            text.Should().NotContain("@s.BlockedCount session@(").And.NotContain("@Session.BlockedCount session@(")
                .And.NotContain("blocking @chain.TotalBlocked session(s)");
        }

        /// <summary>
        /// CHARACTER TRIPWIRE, not the guarantee: the Live Sessions CSV keeps <c>BlockedCount</c> (direct victims) where
        /// it was and APPENDS <c>BlockedInChain</c>, the badge's N, as the last column of the header and of each row
        /// (ruled 2026-09-29, lane blocking-tree-chain-count). The export runs inside the page, so no test renders it.
        /// Every numeric cell is a <c>PageCsv.Number</c> call since K1 (lane antigravity-waves-1-7-land, ruling SR1);
        /// the guarantee for the cells is PageCsvCellCensusTests.
        /// </summary>
        [Fact]
        public void The_sessions_csv_keeps_BlockedCount_and_appends_BlockedInChain()
        {
            var text = ReadRepoFile("Pages/Sessions.razor");
            text.Should().Contain("\"PhysicalReadsPages,IsHeadBlocker,BlockedCount,TranAgeSec,");
            text.Should().Contain(",TempdbCurrentKB,PercentComplete,BlockedInChain\");");
            text.Should().Contain("PageCsv.Number(s.BlockedCount),");
            text.Should().MatchRegex(@"PageCsv\.Number\(s\.PercentComplete\),\s*[\w.]*PageCsv\.Number\(s\.ChainBlockedCount\)\);");
        }

        private static string ReadRepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLTriage.sln"))) dir = dir.Parent;
            dir.Should().NotBeNull("the repo root holds SQLTriage.sln");
            return File.ReadAllText(Path.Combine(dir!.FullName, relative.Replace('/', Path.DirectorySeparatorChar)));
        }
    }
}
