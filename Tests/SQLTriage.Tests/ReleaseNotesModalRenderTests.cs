/* In the name of God, the Merciful, the Compassionate */

using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SQLTriage.Components.Shared;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The What's new window renders the current version's items open and each earlier version in a collapsed native
    /// details element headed by its version (Adrian 2026-10-16: "Group by version, older collapsed"; lane
    /// bundle-whats-new-kit). The installed version.json is supplied through
    /// <see cref="ReleaseNotesKey.InstalledJsonForThisAsyncFlow"/>, set inside the renderer's dispatcher so the modal's
    /// OnInitialized reads it. Rows: S6 (no file), S7 (no earlier), S8, S9 (empty open section), S18, S19.
    /// </summary>
    public class ReleaseNotesModalRenderTests
    {
        private const string CurrentMarker = "Marker current item one.";
        private const string EarlierMarker = "Marker earlier item one.";
        private const string OlderMarker = "Marker older item one.";

        private static async Task<string> RenderModalAsync(string? json)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.None));
            await using var provider = services.BuildServiceProvider();
            await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                using var seam = ReleaseNotesKey.InstalledJsonForThisAsyncFlow(json);
                var output = await renderer.RenderComponentAsync<ReleaseNotesModal>(ParameterView.FromDictionary(
                    new Dictionary<string, object?> { [nameof(ReleaseNotesModal.IsVisible)] = true }));
                return output.ToHtmlString();
            });
        }

        private static int Count(string html, string pattern) => Regex.Matches(html, pattern).Count;

        [Fact]
        public async Task TheCurrentSectionIsOpenAndEachEarlierSectionIsCollapsedUnderItsVersion()
        {
            var html = await RenderModalAsync(ReleaseNotesFixtures.Json("0.99.6", new[] { CurrentMarker + " Body now." },
                ("0.99.5", new[] { EarlierMarker + " Body before." }), ("0.99.4", new[] { OlderMarker + " Body older." })));

            Assert.Contains("release-notes-modal", html);
            Assert.Contains("v0.99.6", html);
            Assert.Equal(2, Count(html, "<details class=\"release-notes-earlier\""));
            Assert.Equal(0, Count(html, "<details[^>]*\\bopen\\b"));
            Assert.Contains(">Version 0.99.5</summary>", html);
            Assert.Contains(">Version 0.99.4</summary>", html);

            // The current item sits before the first details element, open; each earlier item sits inside its own.
            var firstDetails = html.IndexOf("<details", System.StringComparison.Ordinal);
            var current = html.IndexOf("<strong>" + CurrentMarker + "</strong>", System.StringComparison.Ordinal);
            var earlier = html.IndexOf("<strong>" + EarlierMarker + "</strong>", System.StringComparison.Ordinal);
            var older = html.IndexOf("<strong>" + OlderMarker + "</strong>", System.StringComparison.Ordinal);
            Assert.True(current >= 0 && current < firstDetails, "the current item is not rendered open, before the earlier sections");
            Assert.True(earlier > html.IndexOf(">Version 0.99.5</summary>", System.StringComparison.Ordinal), "the 0.99.5 item is not inside its section");
            Assert.True(older > html.IndexOf(">Version 0.99.4</summary>", System.StringComparison.Ordinal), "the 0.99.4 item is not inside its section");
        }

        /// <summary>S7: an older-format file (no whatsnewEarlier) renders the current section and no details element.</summary>
        [Fact]
        public async Task S7_NoEarlierSectionsRendersNoDetails()
        {
            var html = await RenderModalAsync(ReleaseNotesFixtures.Json("0.99.5", new[] { CurrentMarker + " Body now." }));
            Assert.Contains("<strong>" + CurrentMarker + "</strong>", html);
            Assert.DoesNotContain("<details", html);
        }

        /// <summary>S9: no current item and an earlier section: the window still renders, with the earlier section collapsed.</summary>
        [Fact]
        public async Task S9_AnEmptyOpenSectionStillRendersTheEarlierSections()
        {
            var html = await RenderModalAsync(ReleaseNotesFixtures.Json("0.99.6", System.Array.Empty<string>(),
                ("0.99.5", new[] { EarlierMarker + " Body before." })));
            Assert.Contains("release-notes-modal", html);
            Assert.Equal(1, Count(html, "<details class=\"release-notes-earlier\""));
            Assert.Contains("<strong>" + EarlierMarker + "</strong>", html);
        }

        /// <summary>S6: no file, or a file with no item in any section: nothing renders.</summary>
        [Fact]
        public async Task S6_NoFileOrNoItemRendersNothing()
        {
            Assert.DoesNotContain("release-notes-modal", await RenderModalAsync(null));
            Assert.DoesNotContain("release-notes-modal", await RenderModalAsync("{ not json"));
            Assert.DoesNotContain("release-notes-modal",
                await RenderModalAsync(ReleaseNotesFixtures.Json("0.99.6", System.Array.Empty<string>())));
        }

        /// <summary>S8, S18, S19: malformed entries and items are skipped; the rest render.</summary>
        [Fact]
        public async Task S8_S18_S19_MalformedPartsAreSkippedAndTheRestRender()
        {
            const string json = """
                {"version": "0.99.6",
                 "whatsnew": [42, "Marker current item one. Body now."],
                 "whatsnewEarlier": [
                   {"items": ["No version. Body."]},
                   {"version": "0.99.5", "items": []},
                   "not an object",
                   {"version": "0.99.4", "items": [false, "Marker older item one. Body older."]}
                 ]}
                """;
            var html = await RenderModalAsync(json);

            Assert.Contains("<strong>" + CurrentMarker + "</strong>", html);
            Assert.Equal(1, Count(html, "<details class=\"release-notes-earlier\""));
            Assert.Contains(">Version 0.99.4</summary>", html);
            Assert.Contains("<strong>" + OlderMarker + "</strong>", html);
            Assert.DoesNotContain("No version.", html);
        }
    }
}
