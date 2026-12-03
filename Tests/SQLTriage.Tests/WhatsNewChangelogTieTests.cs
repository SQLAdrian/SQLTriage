/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SQLTriage.Components.Shared;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Ties the What's new window (Config/version.json: <c>version</c> + <c>whatsnew</c>, and <c>whatsnewEarlier</c>
    /// sections) to CHANGELOG.md's level-2 headings (lane bundle-whats-new-kit, member M6 as the critic rewrote it):
    /// (1) <c>version</c> is the first heading after [Unreleased], by POSITION, never by version sort (the file carries a
    /// stray 1.0.0 heading and a duplicate 0.85.2); (2) the section versions, current first, are strictly descending and
    /// each earlier one is a heading; (3) no item appears in two sections; (4) every item's headline is a bold bullet under
    /// the heading of its own section's version.
    ///
    /// <para>Clauses 1-3 read STRUCTURE: version.json as a JSON tree and the headings as whole lines.
    /// <b>CLAUSE 4 IS A TRIPWIRE, NOT THE GUARANTEE</b>: it matches characters (a bullet line that starts with the headline
    /// in bold), so a bullet reworded or wrapped differently defeats it. The guarantee is the reviewed release text.</para>
    /// </summary>
    public class WhatsNewChangelogTieTests
    {
        private static readonly Regex Heading = new(@"^## \[(?<v>[^\]]+)\]", RegexOptions.Compiled);

        private sealed record Section(string Version, IReadOnlyList<string> Items);

        private static (List<Section> Sections, string[] Changelog) Read()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var json = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "Config", "version.json")))!;
            var sections = new List<Section>
            {
                new(json["version"]!.GetValue<string>(), json["whatsnew"]!.AsArray().Select(n => n!.GetValue<string>()).ToList()),
            };
            foreach (var entry in json["whatsnewEarlier"]?.AsArray() ?? new JsonArray())
                sections.Add(new(entry!["version"]!.GetValue<string>(),
                    entry!["items"]!.AsArray().Select(n => n!.GetValue<string>()).ToList()));
            return (sections, File.ReadAllLines(Path.Combine(root, "CHANGELOG.md")));
        }

        private static List<(string Version, int Line)> Headings(string[] changelog) =>
            changelog.Select((line, i) => (Match: Heading.Match(line), Line: i))
                .Where(x => x.Match.Success)
                .Select(x => (Version: x.Match.Groups["v"].Value, Line: x.Line))
                .ToList();

        [Fact]
        public void TheVersionIsTheFirstHeadingAfterUnreleased()
        {
            var (sections, changelog) = Read();
            var headings = Headings(changelog);
            var unreleased = headings.FindIndex(h => h.Version == "Unreleased");
            Assert.True(unreleased >= 0 && unreleased + 1 < headings.Count, "CHANGELOG.md has no heading after [Unreleased]");
            Assert.Equal(headings[unreleased + 1].Version, sections[0].Version);
        }

        [Fact]
        public void TheSectionVersionsDescendAndEachEarlierOneIsAHeading()
        {
            var (sections, changelog) = Read();
            Assert.True(sections.Count > 1, "Config/version.json has no whatsnewEarlier sections");
            var headingVersions = Headings(changelog).Select(h => h.Version).ToHashSet(StringComparer.Ordinal);
            for (var i = 1; i < sections.Count; i++)
            {
                Assert.True(Version.Parse(sections[i].Version) < Version.Parse(sections[i - 1].Version),
                    $"whatsnewEarlier {sections[i].Version} is not below {sections[i - 1].Version}");
                Assert.Contains(sections[i].Version, headingVersions);
            }
        }

        [Fact]
        public void NoItemAppearsInTwoSections()
        {
            var (sections, _) = Read();
            var twice = sections.SelectMany(s => s.Items.Select(item => (s.Version, item)))
                .GroupBy(x => x.item, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => string.Join(", ", g.Select(x => x.Version)) + ": " + g.Key)
                .ToList();
            Assert.True(twice.Count == 0, "items in more than one section:\n" + string.Join("\n", twice));
        }

        /// <summary>TRIPWIRE (characters, see the class comment): each headline is a bold bullet under its own version's heading.</summary>
        [Fact]
        public void EveryHeadlineIsABoldBulletUnderItsOwnVersionsHeading()
        {
            var (sections, changelog) = Read();
            var headings = Headings(changelog);
            var missing = new List<string>();
            var checkedItems = 0;
            foreach (var section in sections)
            {
                var at = headings.FindIndex(h => h.Version == section.Version);
                Assert.True(at >= 0, $"CHANGELOG.md has no heading [{section.Version}]");
                var end = at + 1 < headings.Count ? headings[at + 1].Line : changelog.Length;
                var block = changelog.Skip(headings[at].Line + 1).Take(end - headings[at].Line - 1).ToList();
                foreach (var item in section.Items)
                {
                    checkedItems++;
                    var (headline, _) = ReleaseNotesModal.SplitHeadline(item);
                    if (!block.Any(line => line.StartsWith("- **" + headline + "**", StringComparison.Ordinal)))
                        missing.Add($"[{section.Version}] {headline}");
                }
            }
            Assert.True(checkedItems > 0, "liveness: no item was checked");
            Assert.True(missing.Count == 0, "headlines with no bold bullet under their own version's CHANGELOG heading:\n"
                + string.Join("\n", missing));
        }
    }
}
