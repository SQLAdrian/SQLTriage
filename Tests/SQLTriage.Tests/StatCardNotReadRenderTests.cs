/* In the name of God, the Merciful, the Compassionate */

// ── A per-database stat card says how many databases it could not read, RENDERED (invariant I-3, 2026-11-23) ──
//
// WHY THIS FILE EXISTS. A per-database stat card's SQL returns [Value] and [Not Read] (PerDatabasePanelIsolationCensusTests
// rule C5). PartialReadText.Read turns the column into StatValue.NotRead on both paths (CachedStatHonestyTests proves Read
// and the cached preload). This file proves the rest of the chain to the screen:
//   1. StatCard.razor renders <div class="stat-not-read">N databases not read</div> when NotRead > 0, and nothing at 0.
//   2. DynamicPanel.razor passes StatData.NotRead to the card (the NotRead attribute on its StatCard).
//   3. The live path in DynamicDashboard.razor (its "StatCard" load case) sets NotRead from PartialReadText.Read(dt).
//
// WHAT IS REAL HERE. 1 and 2 render the real components through the real Blazor HtmlRenderer (the instrument of
// DataGridErrorBodyRenderTests), with the services DynamicPanel injects.
//
// WHAT IS NOT. 3 is a CHARACTER TRIPWIRE over the razor source, not the guarantee (CLAUDE.md generation rule 2(b)): it
// reads the text of the "StatCard" case and looks for the assignment, so a rename or a reshaped line can walk around it.
// DynamicDashboard's load graph is too heavy for a HtmlRenderer unit test. The window render on a lane copy is a live
// step, not a unit test.
//
// MUTATIONS THAT MUST FAIL: delete the stat-not-read block in StatCard.razor (1 and 2 go red); delete the NotRead
// attribute in DynamicPanel.razor (2 goes red); delete ", NotRead = PartialReadText.Read(dt)" in DynamicDashboard.razor
// (3 goes red).

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    public class StatCardNotReadRenderTests
    {
        private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            // DynamicPanel injects these; a component with an unresolvable injected service cannot be constructed.
            services.AddSingleton<Microsoft.JSInterop.IJSRuntime>(new FakeJsRuntime());
            services.AddSingleton<LocalLogService>();
            services.AddSingleton<GlobalInstanceSelector>();
            await using var provider = services.BuildServiceProvider();
            var loggerFactory = provider.GetRequiredService<ILoggerFactory>();

            await using var renderer = new HtmlRenderer(provider, loggerFactory);
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var output = await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters));
                return output.ToHtmlString();
            });
        }

        private static Dictionary<string, object?> CardParameters(int? notRead)
        {
            var p = new Dictionary<string, object?>
            {
                ["Label"] = "Forced Plans Active",
                ["Value"] = 0.0,
                ["Unit"] = " plans",
                ["Color"] = "#4caf50",
                ["ValueFormat"] = "N0",
            };
            if (notRead is { } n) p["NotRead"] = n;
            return p;
        }

        [Theory]
        [InlineData(2, "<div class=\"stat-not-read\">2 databases not read</div>")]
        [InlineData(1, "<div class=\"stat-not-read\">1 database not read</div>")]
        public async Task The_stat_card_says_how_many_databases_it_could_not_read(int notRead, string expected)
        {
            var html = await RenderAsync<StatCard>(CardParameters(notRead));
            Assert.Contains(expected, html);
            Assert.True(html.IndexOf("stat-unit", StringComparison.Ordinal) < html.IndexOf("stat-not-read", StringComparison.Ordinal),
                "the note sits under the unit");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public async Task The_stat_card_shows_no_note_when_every_database_was_read(int? notRead)
        {
            var html = await RenderAsync<StatCard>(CardParameters(notRead));
            Assert.DoesNotContain("stat-not-read", html);
            Assert.DoesNotContain("not read", html);
        }

        private static async Task<string> RenderPanelAsync(int notRead)
        {
            var panel = new PanelDefinition { Id = "qs.forced_plans", Title = "Forced Plans Active", PanelType = "StatCard", StatUnit = " plans", ValueFormat = "N0" };
            var stat = new StatValue { Label = "Forced Plans Active", Value = 0, Unit = " plans", Color = "#4caf50", NotRead = notRead };
            return await RenderAsync<DynamicPanel>(new Dictionary<string, object?> { ["Panel"] = panel, ["StatData"] = stat });
        }

        [Fact]
        public async Task The_dashboard_panel_passes_the_not_read_count_to_the_card()
        {
            Assert.Contains("<div class=\"stat-not-read\">3 databases not read</div>", await RenderPanelAsync(3));
            Assert.DoesNotContain("stat-not-read", await RenderPanelAsync(0));
        }

        /// <summary>CHARACTER TRIPWIRE (see the file header): the live load path's "StatCard" case in DynamicDashboard.razor
        /// builds its StatValue with NotRead from PartialReadText.Read(dt), the same reader the cached preload calls.</summary>
        [Fact]
        public void The_live_stat_card_path_reads_the_not_read_count()
        {
            var text = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Components", "Shared", "DynamicDashboard.razor"));
            const string Case = "case \"StatCard\":";
            var at = text.IndexOf(Case, StringComparison.Ordinal);
            Assert.True(at >= 0 && text.IndexOf(Case, at + 1, StringComparison.Ordinal) < 0,
                "HARNESS: DynamicDashboard.razor must hold exactly one 'case \"StatCard\":' (the load switch); the tripwire cannot find the live path");
            var end = text.IndexOf("break;", at, StringComparison.Ordinal);
            Assert.True(end > at, "HARNESS: the StatCard case has no break;");
            var body = text.Substring(at, end - at);
            Assert.Contains("new StatValue", body);
            Assert.Contains("NotRead = PartialReadText.Read(dt)", body);
        }
    }
}
