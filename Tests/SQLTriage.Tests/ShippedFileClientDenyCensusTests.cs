/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT (lane scrub-client-name, 2026-10-01): NO FILE THAT SQLTRIAGE SHIPS, IN ANY PROFILE, CONTAINS A TERM
    /// FROM .handoff/.publicclient-deny. Until this class, the only reader of that list was gate 4 of
    /// scripts/verify-public-tree.ps1, which polices the PUBLIC TREE only: nothing checked the community, full or
    /// full+private kits, and a client name sat in a shipped script in every profile.
    ///
    /// <para>THE SHIPPED SET is enumerated from STRUCTURE, per profile: `dotnet msbuild SQLTriage.csproj -getItem`
    /// (evaluation only, no targets run) returns the evaluated Compile, Content, None and EmbeddedResource items,
    /// including the SDK's implicit .cs/.razor globs and every Remove/Update in SQLTriage.csproj and
    /// buildprofile.targets. An item counts as shipped when it is compiled into the product (Compile, EmbeddedResource,
    /// a .razor/.cshtml Content item) or copied beside it (CopyToOutputDirectory or CopyToPublishDirectory is Always,
    /// PreserveNewest or IfDifferent). No path is hand-listed, so a newly shipped file is covered without editing this
    /// class. Out of reach, stated plainly: the BlazorHybridBridge ProjectReference (another repo) and NuGet package
    /// payloads that are not items of this project.</para>
    ///
    /// <para>⚠ A CHARACTER TRIPWIRE, NOT THE GUARANTEE (CLAUDE.md generation rule 2(b)): the enumeration reads
    /// structure, but the check itself scans CHARACTERS of file contents, line by line, with the verifier's own rule:
    /// each non-blank, non-# line of the list trimmed, wrapped in (?:...), joined with |, case-insensitive; a line
    /// whose only hit is the SBOM tool name "cyclonedx" does not count. Binary extensions are skipped exactly as
    /// the verifier's $binaryExt skips them, so a name inside an image or a compressed payload is not seen. A name
    /// assembled at run time, split across lines or encoded is not seen either.</para>
    ///
    /// <para>FAILS CLOSED when .handoff/ is absent, when the list is missing or yields no rule, when an evaluation
    /// fails or yields no shipped file, or when a profile's anchors (a .cs item, a .razor item, sp_triage.sql) are
    /// missing from its shipped set: a broken enumeration must not read as clean. Failure messages name the file,
    /// the line and the RULE NUMBER, never the matched text, so a test log does not republish the name it polices.</para>
    ///
    /// <para>.handoff/ IS DEV-ONLY, BUT THIS FILE IS NOT: Tests/** is allow-listed for the public snapshot, where this
    /// class goes red (fail closed), as CommunityAssemblyGatedNeedleCensusTests does. Before the next publish-public,
    /// deny it in .handoff/.publicignore or give it the verifier's public-tree skip.</para>
    /// </summary>
    public sealed class ShippedFileClientDenyCensusTests
    {
        private readonly ITestOutputHelper _out;
        public ShippedFileClientDenyCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>scripts/verify-public-tree.ps1 $binaryExt, copied: the verifier does not read these as text.</summary>
        private static readonly HashSet<string> BinaryExt = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".ico", ".bmp", ".svg", ".dll", ".exe", ".pdb",
            ".db", ".dat", ".zip", ".7z", ".tar", ".gz", ".br", ".woff", ".woff2", ".ttf",
            ".eot", ".otf", ".pfx", ".snk", ".wasm", ".mp4", ".aesgcm",
        };

        private static readonly string[] ItemTypes = { "Compile", "Content", "None", "EmbeddedResource" };
        private static readonly HashSet<string> CopyValues = new(StringComparer.OrdinalIgnoreCase) { "Always", "PreserveNewest", "IfDifferent" };

        public static IEnumerable<object[]> Profiles() => new[]
        {
            new object[] { "community", "-p:SQLTriageProfile=community -p:SQLTriagePrivate=false" },
            new object[] { "full", "-p:SQLTriageProfile=full -p:SQLTriagePrivate=false" },
            new object[] { "full+private", "-p:SQLTriageProfile=full -p:SQLTriagePrivate=true" },
        };

        [Theory]
        [MemberData(nameof(Profiles))]
        public void No_shipped_file_carries_a_client_deny_term(string profile, string properties)
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var rules = LoadRules(root);
            var joined = Join(rules);
            _out.WriteLine($"profile {profile}: {rules.Count} rules loaded from .handoff/.publicclient-deny");

            var shipped = ShippedFiles(root, properties, out var evaluated);
            _out.WriteLine($"profile {profile}: {evaluated} items evaluated, {shipped.Count} shipped files");
            Assert.True(shipped.Count > 0, $"profile {profile}: the evaluation yielded ZERO shipped files (fail-closed)");
            Assert.True(shipped.Any(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)), $"profile {profile}: no shipped .cs item: a broken evaluation, not a clean tree");
            Assert.True(shipped.Any(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)), $"profile {profile}: no shipped .razor item: a broken evaluation, not a clean tree");
            Assert.True(shipped.Any(f => f.EndsWith(Path.Combine("scripts", "SQLDBA.ORG.sp_triage.sql"), StringComparison.OrdinalIgnoreCase)),
                $"profile {profile}: scripts/SQLDBA.ORG.sp_triage.sql (shipped in every profile) is not in the shipped set: a broken predicate");

            int scanned = 0, binary = 0, missing = 0;
            var hits = new List<string>();
            foreach (var file in shipped)
            {
                if (BinaryExt.Contains(Path.GetExtension(file))) { binary++; continue; }
                if (!File.Exists(file)) { missing++; _out.WriteLine($"  not on disk (not scanned): {Rel(root, file)}"); continue; }
                scanned++;
                hits.AddRange(ScanFile(file, rules, joined).Select(h => $"{Rel(root, file)}:{h}"));
            }
            _out.WriteLine($"profile {profile}: {scanned} text files scanned, {binary} binary skipped, {missing} not on disk, {hits.Count} hit lines");
            Assert.True(scanned > 0, $"profile {profile}: zero text files scanned (fail-closed)");
            Assert.True(hits.Count == 0,
                $"profile {profile}: {hits.Count} line(s) in shipped files match a client deny rule (file:line rule#N, N counts the list's rules from 1; " +
                "the matched text is withheld on purpose):" + Environment.NewLine + string.Join(Environment.NewLine, hits.Take(50)));
        }

        /// <summary>POSITIVE CONTROL: the same reader and matcher find at least one rule in the deny list's own text, so a
        /// matcher that can never hit cannot turn the census green.</summary>
        [Fact]
        public void The_matcher_finds_the_deny_lists_own_terms()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var rules = LoadRules(root);
            var hits = ScanFile(Path.Combine(root, ".handoff", ".publicclient-deny"), rules, Join(rules));
            _out.WriteLine($"{rules.Count} rules; {hits.Count} hit lines in the list's own text");
            Assert.True(hits.Count > 0, "the matcher found no rule in the deny list's own text: it cannot be trusted to find one anywhere");
        }

        /// <summary>verify-public-tree.ps1 Read-RuleLines: drop blank and '#' lines, trim. Fails CLOSED.</summary>
        internal static List<string> LoadRules(string repoRoot)
        {
            var handoff = Path.Combine(repoRoot, ".handoff");
            Assert.True(Directory.Exists(handoff),
                ".handoff/ is absent under " + repoRoot + ". This census is dev-tree-only (see the class comment): it must not pass over nothing.");
            var listPath = Path.Combine(handoff, ".publicclient-deny");
            Assert.True(File.Exists(listPath), "client deny list missing at " + listPath + " while .handoff/ is present (fail-closed, as the verifier)");
            var rules = File.ReadAllLines(listPath)
                .Where(l => !Regex.IsMatch(l, @"^\s*#") && Regex.IsMatch(l, @"\S"))
                .Select(l => l.Trim())
                .ToList();
            Assert.True(rules.Count > 0, "client deny list at " + listPath + " yields ZERO rules: the scan would pass vacuously (fail-closed, as the verifier)");
            return rules;
        }

        private static Regex Rx(string pattern) =>
            new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

        private static Regex Join(IReadOnlyList<string> rules) => Rx(string.Join("|", rules.Select(r => "(?:" + r + ")")));

        /// <summary>Gate 4's line rule. Returns "line rule#N" per hit line, never the matched text.</summary>
        internal static List<string> ScanFile(string path, IReadOnlyList<string> rules, Regex joined)
        {
            var result = new List<string>();
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!joined.IsMatch(lines[i])) continue;
                var stripped = Regex.Replace(lines[i], "(?i)cyclonedx", "");
                if (!joined.IsMatch(stripped)) continue;
                var which = Enumerable.Range(0, rules.Count).Where(r => Rx(rules[r]).IsMatch(stripped)).Select(r => "#" + (r + 1));
                result.Add($"{i + 1} rule{string.Join(",", which)}");
            }
            return result;
        }

        /// <summary>Every shipped file of one profile, from `dotnet msbuild -getItem` (evaluation only).</summary>
        private List<string> ShippedFiles(string root, string properties, out int evaluated)
        {
            var csproj = Path.Combine(root, "SQLTriage.csproj");
            Assert.True(File.Exists(csproj), "SQLTriage.csproj not found at " + csproj);
            var args = $"msbuild \"{csproj}\" -nologo -p:Configuration=Release {properties} " + string.Join(" ", ItemTypes.Select(t => "-getItem:" + t));

            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            var psi = new ProcessStartInfo(!string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // The test host inherits the outer build's MSBuild variables; a clean evaluation must not.
            foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
                psi.Environment.Remove(key);
            psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";

            var run = BoundedProcess.Run(psi, TimeSpan.FromSeconds(180), "dotnet msbuild -getItem");
            Assert.True(run.Finished, run.TimeoutMessage + " (fail-closed): " + args);
            Assert.True(run.ExitCode == 0, $"dotnet msbuild -getItem exited {run.ExitCode} (fail-closed): {args}{Environment.NewLine}{run.Stderr}{run.Stdout}");

            using var doc = JsonDocument.Parse(run.Stdout);
            var items = doc.RootElement.GetProperty("Items");
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            evaluated = 0;
            foreach (var type in ItemTypes)
            {
                if (!items.TryGetProperty(type, out var list)) continue;
                foreach (var item in list.EnumerateArray())
                {
                    evaluated++;
                    if (Shipped(type, item)) files.Add(Meta(item, "FullPath"));
                }
            }
            return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool Shipped(string type, JsonElement item)
        {
            if (type is "Compile" or "EmbeddedResource") return true;
            var ext = Meta(item, "Extension");
            if (type == "Content" && (ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) || ext.Equals(".cshtml", StringComparison.OrdinalIgnoreCase))) return true;
            return CopyValues.Contains(Meta(item, "CopyToOutputDirectory")) || CopyValues.Contains(Meta(item, "CopyToPublishDirectory"));
        }

        private static string Meta(JsonElement item, string name) =>
            item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        private static string Rel(string root, string full) => Path.GetRelativePath(root, full).Replace('\\', '/');
    }
}
