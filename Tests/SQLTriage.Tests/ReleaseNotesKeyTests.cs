/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SQLTriage.Components.Shared;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// <see cref="ReleaseNotesKey"/> and <see cref="ReleaseNotesContent"/>: the key that decides when the What's new
    /// window opens is version + "#" + the first 12 hex of the SHA-256 of every shown item (ruling M3, lane
    /// bundle-whats-new-kit, 2026-11-10), and the one parse behind both the key and the window. Rows are the brief's
    /// shape table: S2/S4 (a same-version update with new text opens, the old stored form never matches), S5/S17
    /// (buildNumber plays no part), S6 (no file, no version), S8, S18, S19 (malformed shapes skipped).
    /// </summary>
    public class ReleaseNotesKeyTests
    {
        private static string ExpectedKey(string version, IEnumerable<string> items)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", items)));
            return version + "#" + System.Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }

        [Fact]
        public void TheKeyIsTheVersionAndAHashOfEveryItemInFileOrder()
        {
            var json = ReleaseNotesFixtures.Json("0.99.6", new[] { "New one. Body.", "New two. Body." },
                ("0.99.5", new[] { "Old one. Body." }), ("0.99.4", new[] { "Older one. Body." }));

            var key = ReleaseNotesKey.From(json);

            Assert.Equal(ExpectedKey("0.99.6", new[] { "New one. Body.", "New two. Body.", "Old one. Body.", "Older one. Body." }), key);
            Assert.Matches("^0\\.99\\.6#[0-9a-f]{12}$", key);
        }

        /// <summary>S2: an install that closed the window on 4997..5254 stored the bare version. It never equals a key.</summary>
        [Fact]
        public void S2_TheOldStoredFormNeverEqualsTheKeyOfTheSameVersion()
        {
            var key = ReleaseNotesKey.From(ReleaseNotesFixtures.Json("0.99.5", new[] { "Item. Body." }));
            Assert.NotEqual("0.99.5", key);
            Assert.StartsWith("0.99.5#", key);
        }

        /// <summary>S4: the same version with one new item is a different key, so a same-version update opens the window once.</summary>
        [Fact]
        public void S4_NewTextUnderTheSameVersionIsANewKey()
        {
            var before = ReleaseNotesKey.From(ReleaseNotesFixtures.Json("0.99.5", new[] { "Item. Body." }));
            var after = ReleaseNotesKey.From(ReleaseNotesFixtures.Json("0.99.5", new[] { "Item. Body.", "Added. Body." }));
            var reworded = ReleaseNotesKey.From(ReleaseNotesFixtures.Json("0.99.5", new[] { "Item. Body changed." }));
            Assert.NotEqual(before, after);
            Assert.NotEqual(before, reworded);
        }

        /// <summary>S5 and S17: buildNumber (missing, not a number, or the CI seed) plays no part, so a re-cut with the same text stays shut.</summary>
        [Fact]
        public void S5_S17_BuildNumberPlaysNoPart()
        {
            var a = JsonNode.Parse(ReleaseNotesFixtures.Json("0.99.6", new[] { "Item. Body." }))!.AsObject();
            var b = a.DeepClone().AsObject();
            var c = a.DeepClone().AsObject();
            a["buildNumber"] = 4615;
            b["buildNumber"] = "not a number";
            c.Remove("buildNumber");

            var key = ReleaseNotesKey.From(a.ToJsonString());
            Assert.Equal(key, ReleaseNotesKey.From(b.ToJsonString()));
            Assert.Equal(key, ReleaseNotesKey.From(c.ToJsonString()));
            Assert.NotEqual("", key);
        }

        /// <summary>S6: no file, an unparsable file, a root that is not an object, or no version: no key, so no window.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("{ not json")]
        [InlineData("[1, 2]")]
        [InlineData("{\"whatsnew\": [\"Item. Body.\"]}")]
        [InlineData("{\"version\": 5, \"whatsnew\": [\"Item. Body.\"]}")]
        public void S6_NoVersionMeansNoKey(string? json)
        {
            Assert.Equal("", ReleaseNotesKey.From(json));
        }

        /// <summary>S18: an item that is not a JSON string is skipped in every section; the rest stay, in order.</summary>
        [Fact]
        public void S18_ANonStringItemIsSkipped()
        {
            const string json = """
                {"version": "0.99.6",
                 "whatsnew": ["One. Body.", 7, null, {"x": 1}, "Two. Body."],
                 "whatsnewEarlier": [{"version": "0.99.5", "items": [true, "Old. Body."]}]}
                """;

            var content = ReleaseNotesContent.Parse(json);

            Assert.Equal(new[] { "One. Body.", "Two. Body." }, content.Current);
            Assert.Single(content.Earlier);
            Assert.Equal(new[] { "Old. Body." }, content.Earlier[0].Items);
            Assert.Equal(ExpectedKey("0.99.6", new[] { "One. Body.", "Two. Body.", "Old. Body." }), ReleaseNotesKey.From(json));
        }

        /// <summary>S8: an earlier entry with no version or no item is skipped. S19: an entry that is not an object is skipped.</summary>
        [Fact]
        public void S8_S19_AnEarlierEntryWithNoVersionNoItemOrNotAnObjectIsSkipped()
        {
            const string json = """
                {"version": "0.99.6", "whatsnew": ["Now. Body."],
                 "whatsnewEarlier": [
                   {"items": ["No version. Body."]},
                   {"version": "0.99.5", "items": []},
                   {"version": "0.99.4"},
                   "not an object",
                   {"version": "0.99.3", "items": ["Kept. Body."]}
                 ]}
                """;

            var content = ReleaseNotesContent.Parse(json);

            Assert.Single(content.Earlier);
            Assert.Equal("0.99.3", content.Earlier[0].Version);
            Assert.Equal(ExpectedKey("0.99.6", new[] { "Now. Body.", "Kept. Body." }), ReleaseNotesKey.From(json));
        }

        /// <summary>S19: whatsnewEarlier that is not an array is treated as absent; S7: absent means the current section only.</summary>
        [Theory]
        [InlineData("{\"version\": \"0.99.6\", \"whatsnew\": [\"Now. Body.\"], \"whatsnewEarlier\": {\"version\": \"0.99.5\"}}")]
        [InlineData("{\"version\": \"0.99.6\", \"whatsnew\": [\"Now. Body.\"], \"whatsnewEarlier\": \"0.99.5\"}")]
        [InlineData("{\"version\": \"0.99.6\", \"whatsnew\": [\"Now. Body.\"]}")]
        public void S7_S19_NoEarlierArrayMeansTheCurrentSectionOnly(string json)
        {
            var content = ReleaseNotesContent.Parse(json);
            Assert.Empty(content.Earlier);
            Assert.Equal(new[] { "Now. Body." }, content.Current);
            Assert.True(content.HasAny);
            Assert.Equal(ExpectedKey("0.99.6", new[] { "Now. Body." }), ReleaseNotesKey.From(json));
        }

        /// <summary>S9: an empty open section with an earlier section still has something to show, and a key.</summary>
        [Fact]
        public void S9_AnEmptyOpenSectionWithAnEarlierSectionStillShows()
        {
            var json = ReleaseNotesFixtures.Json("0.99.6", System.Array.Empty<string>(), ("0.99.5", new[] { "Old. Body." }));
            var content = ReleaseNotesContent.Parse(json);
            Assert.Empty(content.Current);
            Assert.True(content.HasAny);
            Assert.Equal(ExpectedKey("0.99.6", new[] { "Old. Body." }), ReleaseNotesKey.From(json));
        }

        /// <summary>The test seam supplies the installed file for this async flow only, and null means no file (S6).</summary>
        [Fact]
        public void TheSeamSuppliesTheInstalledFileForThisFlowOnly()
        {
            var json = ReleaseNotesFixtures.Json("0.99.6", new[] { "Seam. Body." });
            using (ReleaseNotesKey.InstalledJsonForThisAsyncFlow(json))
                Assert.Equal(ReleaseNotesKey.From(json), ReleaseNotesKey.Current());
            using (ReleaseNotesKey.InstalledJsonForThisAsyncFlow(null))
                Assert.Equal("", ReleaseNotesKey.Current());
        }

        /// <summary>
        /// S23: the test seam stays a test seam. <see cref="ReleaseNotesKey.InstalledJsonForThisAsyncFlow"/> replaces the
        /// installed config/version.json for one async flow, so product code that called it could hide or fake the What's new
        /// window. No product file may call it; the one hit allowed is its own declaration (verifier V-L5, fix round 1).
        ///
        /// <para><b>TRIPWIRE, NOT THE GUARANTEE</b> (CLAUDE.md generation rule 2(b)): this reads source CHARACTERS (every
        /// .cs and .razor file outside Tests, bin, obj, .git, .vs and node_modules, comment lines skipped), so a call written
        /// through a delegate, reflection or a split line hides from it. The IL-walk shape of this guard is
        /// CredentialProtectionCallerCensusTests.No_product_code_overrides_the_primary_protection.</para>
        /// </summary>
        [Fact]
        public void S23_NoProductCodeCallsTheInstalledJsonSeam()
        {
            const string seam = nameof(ReleaseNotesKey.InstalledJsonForThisAsyncFlow);
            var root = RawPassedScan.RepoRoot().FullName;
            var callers = new List<string>();
            var declarations = new List<string>();
            var files = 0;
            foreach (var file in ProductSources(root))
            {
                files++;
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (!line.Contains(seam, StringComparison.Ordinal)) continue;
                    if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal)
                        || line.StartsWith("/*", StringComparison.Ordinal)) continue;
                    var site = $"{Path.GetRelativePath(root, file)}:{i + 1}: {line}";
                    if (line.StartsWith("internal static IDisposable " + seam + "(", StringComparison.Ordinal)) declarations.Add(site);
                    else callers.Add(site);
                }
            }

            Assert.True(files > 100, $"liveness: only {files} product source files were read under {root}");
            Assert.True(declarations.Count == 1,
                "liveness: the scan must see the seam's own declaration exactly once, found:\n" + string.Join("\n", declarations));
            Assert.True(callers.Count == 0,
                "product code calls the What's new test seam. It exists so a test can supply its own version.json; product code "
                + "that calls it changes which What's new key is stored and compared. WHAT TO CHECK: why the call is there. It "
                + "should not be.\n" + string.Join("\n", callers));
        }

        private static readonly HashSet<string> NotProductFolders =
            new(StringComparer.OrdinalIgnoreCase) { "Tests", "bin", "obj", ".git", ".vs", "node_modules" };

        private static IEnumerable<string> ProductSources(string folder)
        {
            foreach (var file in Directory.EnumerateFiles(folder))
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
                    yield return file;
            foreach (var sub in Directory.EnumerateDirectories(folder))
                if (!NotProductFolders.Contains(Path.GetFileName(sub)))
                    foreach (var file in ProductSources(sub))
                        yield return file;
        }
    }

    /// <summary>version.json text for the What's new tests, built as a JSON tree so no item needs hand escaping.</summary>
    internal static class ReleaseNotesFixtures
    {
        internal static string Json(string version, IEnumerable<string> current, params (string Version, string[] Items)[] earlier)
        {
            var root = new JsonObject
            {
                ["version"] = version,
                ["buildNumber"] = 5300,
                ["buildDate"] = "2026-11-10",
                ["whatsnew"] = Strings(current),
            };
            if (earlier.Length > 0)
                root["whatsnewEarlier"] = new JsonArray(earlier
                    .Select(e => (JsonNode?)new JsonObject { ["version"] = e.Version, ["items"] = Strings(e.Items) })
                    .ToArray());
            return root.ToJsonString();
        }

        private static JsonArray Strings(IEnumerable<string> items)
            => new JsonArray(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
    }
}
