/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Data;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-1 for the live.blocking panel (lane blocking-tree-chain-count, 2026-09-29): the Blocking Chains head row says
    /// how many sessions the head blocks through <see cref="SQLTriage.Data.BlockingChainCount"/>, the same words as the
    /// Live Sessions badge and "What hurts now". Before, the chain 60 -> 63 -> 114 read "blocking 2 session(s)" with no
    /// "(1 directly)" (meta evidence/live-pain-now-2026-09-27/gate3/live/chain-AG2.log), and a repeated waiter row was
    /// counted twice. Rendered through the real Blazor HtmlRenderer; BlockingTreeViewer injects nothing and compiles in
    /// both profiles, so this class is ungated.
    /// </summary>
    public sealed class BlockingTreeViewerCountRenderTests
    {
        private static string VisibleText(string html)
            => System.Net.WebUtility.HtmlDecode(
                Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ").Trim());

        /// <summary>The live.blocking column set BlockingTreeViewer reads; one row per blocked session.</summary>
        private static DataTable Rows(params (string Waiter, string Blocker)[] edges)
        {
            var dt = new DataTable();
            foreach (var c in new[] { "WaitSpid", "BlockerSpid", "DatabaseName", "WaitType", "WaitDurationMs", "WaitStatement", "BlockerStatement", "LockType" })
                dt.Columns.Add(c);
            foreach (var (waiter, blocker) in edges)
            {
                var row = dt.NewRow();
                row["WaitSpid"] = waiter;
                row["BlockerSpid"] = blocker;
                row["DatabaseName"] = "Sales";
                row["WaitType"] = "LCK_M_U";
                row["WaitDurationMs"] = "12000";
                row["WaitStatement"] = "UPDATE dbo.Orders SET x = 1";
                row["BlockerStatement"] = "BEGIN TRAN";
                row["LockType"] = "KEY";
                dt.Rows.Add(row);
            }
            return dt;
        }

        private static async Task<string> RenderAsync(DataTable data)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
            await using var provider = services.BuildServiceProvider();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();

            await using var renderer = new HtmlRenderer(provider, loggerFactory);
            var html = await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["BlockingData"] = data,
                    ["Queried"] = true,
                });
                var output = await renderer.RenderComponentAsync<BlockingTreeViewer>(parameters);
                return output.ToHtmlString();
            });
            return VisibleText(html);
        }

        [Fact]
        public async Task A_three_level_chain_counts_every_session_beneath_the_head_and_says_how_many_directly()
        {
            var text = await RenderAsync(Rows(("63", "60"), ("114", "63")));

            text.Should().Contain("blocking 2 sessions (1 directly)");
            text.Should().Contain("2 blocked session(s) · 1 head blocker(s)");
            text.Should().NotContain("blocking 2 session(s)");
        }

        /// <summary>
        /// An operator-edited panel body can return a waiter twice. The tree LISTS what the rows hold, and the count
        /// reads the rows as edges, so 63 counts once: the tree's old count said "blocking 3 session(s)" here.
        /// </summary>
        [Fact]
        public async Task A_repeated_waiter_row_counts_once()
        {
            var text = await RenderAsync(Rows(("63", "60"), ("63", "60"), ("114", "63")));

            text.Should().Contain("blocking 2 sessions (1 directly)");
            text.Should().Contain("2 blocked session(s) · 1 head blocker(s)");
        }

        [Fact]
        public async Task A_head_that_blocks_everyone_directly_says_no_directly_and_the_summary_adds_up_each_head()
        {
            var text = await RenderAsync(Rows(("63", "60"), ("64", "60"), ("90", "80")));

            text.Should().Contain("blocking 2 sessions");
            text.Should().NotContain("directly");
            text.Should().Contain("blocking 1 session");
            text.Should().NotContain("blocking 1 session(s)");
            text.Should().Contain("3 blocked session(s) · 2 head blocker(s)");
        }
    }
}
