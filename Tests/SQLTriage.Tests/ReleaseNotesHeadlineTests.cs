/* In the name of God, the Merciful, the Compassionate */

using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using SQLTriage.Components.Shared;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The "What's new" window shows each whatsnew item's first sentence in bold
    /// (<see cref="ReleaseNotesModal.SplitHeadline"/>). Born 2026-10-15 (lane release-kit-recut-from-main,
    /// queue item whatsnew-window-renders-bold): the window prints version.json text literally, so the
    /// 0.99.1 items' "**" markers showed as asterisks, and 0.99.3 dropped the bold altogether.
    /// </summary>
    public class ReleaseNotesHeadlineTests
    {
        [Theory]
        [InlineData("SQLTriage uses less memory. The program file is larger.", "SQLTriage uses less memory.", " The program file is larger.")]
        [InlineData("Ships version 10.0.13 of the package. Scanners flag 10.0.12.", "Ships version 10.0.13 of the package.", " Scanners flag 10.0.12.")]
        [InlineData("One sentence only.", "", "One sentence only.")]
        [InlineData("No full stop at all", "", "No full stop at all")]
        [InlineData(". Leading stop", "", ". Leading stop")]
        public void SplitHeadline_EndsAtFirstSentenceAndKeepsTheSpace(string note, string headline, string rest)
        {
            var (h, r) = ReleaseNotesModal.SplitHeadline(note);
            Assert.Equal(headline, h);
            Assert.Equal(rest, r);
            Assert.Equal(note, h + r);
        }

        /// <summary>
        /// Every item of EVERY section: the open <c>whatsnew</c> and each <c>whatsnewEarlier[*].items</c> (lane
        /// bundle-whats-new-kit, critic M2). The open section is never empty, and each earlier entry has a version and at
        /// least one item, so the shipped file never relies on the window's skip rules (ReleaseNotesContent).
        /// </summary>
        [Fact]
        public void EveryShippedWhatsNewItem_HasABoldHeadlineAndNoMarkup()
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "version.json");
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            var items = root["whatsnew"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.NotEmpty(items);

            var earlier = root["whatsnewEarlier"]?.AsArray();
            Assert.True(earlier != null && earlier.Count > 0, "Config/version.json has no whatsnewEarlier sections");
            foreach (var entry in earlier!)
            {
                var version = entry!["version"]?.GetValue<string>() ?? "";
                var sectionItems = entry!["items"]?.AsArray().Select(n => n!.GetValue<string>()).ToList() ?? new();
                Assert.True(version.Length > 0, "a whatsnewEarlier entry has no version");
                Assert.True(sectionItems.Count > 0, $"whatsnewEarlier {version} has no items");
                items.AddRange(sectionItems);
            }

            foreach (var item in items)
            {
                Assert.DoesNotContain("**", item);
                Assert.DoesNotContain("<", item);
                var (h, r) = ReleaseNotesModal.SplitHeadline(item);
                Assert.True(h.Length > 0 && h.EndsWith("."), $"no headline sentence: {item}");
                Assert.True(r.StartsWith(" ") && r.Trim().Length > 0, $"no body after the headline: {item}");
            }
        }
    }
}
