/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-FP1 (lane guide-footprint-claim-and-keep-option): every client-facing claim about SQLTriage's footprint on a
    /// SQL Server is true in every mode. Full Diagnostics (/fullaudit) installs helper procedures and result tables in
    /// master, so "nothing installed", "no footprint", "installs nothing", "no writes", "no schema changes" and "the only
    /// surfaces that write" may appear on a client-facing surface only when the same line scopes them to the health
    /// checks (or the read path) or names Full Diagnostics.
    ///
    /// <para><b>THIS IS A CHARACTER TRIPWIRE, NOT A GUARANTEE.</b> It enumerates the surface FILES structurally (directory
    /// walks over Pages/**, Components/**, docs/** and the named root files) but it judges their TEXT by scanning
    /// characters one line at a time: a claim worded differently, split across two lines, or qualified by a word in the
    /// previous sentence passes it. The guarantee is the reviewed copy. The phrase list is the set of false claims found
    /// on 2026-10-13 (meta queue item sqltriage-guide-nothing-installed-claim) plus their obvious inflections.</para>
    ///
    /// <para>Surfaces (critic ruling R11): Pages/** and Components/** (.razor, .cs, .html), README.md, README.public.md,
    /// CHANGELOG.md, Config/version.json, docs/**/*.md except docs/design/** and docs/DIG_DEEPER_PLAN.md (internal
    /// plans), docs/_includes/*.html, installer/*.iss.</para>
    /// </summary>
    public class FootprintClaimCensusTests
    {
        private readonly ITestOutputHelper _out;
        public FootprintClaimCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>A footprint claim. Unqualified, each is false while Full Diagnostics exists.</summary>
        internal static readonly Regex Claim = new(
            @"nothing installed|no footprint|installs? nothing|no writes|no schema changes?|changes? no schema|"
            + @"only surfaces? that writes?|nothing is deployed|nothing on the target|never writes|does not write to monitored|no software",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>A scope that makes a claim true: the health checks, the read path, or a line that names Full Diagnostics.</summary>
        internal static readonly Regex Qualifier = new(
            @"health[- ]checks?|Full Diagnostics|read path|\b(every|each|the) checks?\b|\bchecks are\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static IReadOnlyList<string> Surfaces(string root)
        {
            var files = new List<string>();
            foreach (var dir in new[] { "Pages", "Components" })
                files.AddRange(Walk(Path.Combine(root, dir), f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".html", StringComparison.OrdinalIgnoreCase)));
            foreach (var f in new[] { "README.md", "README.public.md", "CHANGELOG.md", Path.Combine("Config", "version.json") })
                files.Add(Path.Combine(root, f));
            var docs = Path.Combine(root, "docs");
            var design = Path.Combine(docs, "design") + Path.DirectorySeparatorChar;
            files.AddRange(Walk(docs, f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                && !f.StartsWith(design, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetFileName(f), "DIG_DEEPER_PLAN.md", StringComparison.OrdinalIgnoreCase)));
            files.AddRange(Directory.GetFiles(Path.Combine(docs, "_includes"), "*.html"));
            var installer = Path.Combine(root, "installer");
            if (Directory.Exists(installer)) files.AddRange(Directory.GetFiles(installer, "*.iss"));
            return files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IEnumerable<string> Walk(string dir, Func<string, bool> keep) =>
            Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                    && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .Where(keep);

        /// <summary>The lines on the surfaces that carry an unqualified footprint claim ("file:line: text").</summary>
        internal static IReadOnlyList<string> Offenders(string root, IEnumerable<string> surfaces, out int claimLines)
        {
            var bad = new List<string>();
            claimLines = 0;
            foreach (var f in surfaces)
            {
                var lines = File.ReadAllLines(f);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!Claim.IsMatch(lines[i])) continue;
                    claimLines++;
                    if (!Qualifier.IsMatch(lines[i]))
                        bad.Add($"{Path.GetRelativePath(root, f)}:{i + 1}: {lines[i].Trim()}");
                }
            }
            return bad;
        }

        [Fact]
        public void No_client_facing_surface_carries_an_unqualified_footprint_claim()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var surfaces = Surfaces(root);
            // Liveness: the walk found the surfaces this census exists for, and every named file is there.
            foreach (var f in surfaces) File.Exists(f).Should().BeTrue($"{f} is a named surface");
            surfaces.Should().Contain(f => f.EndsWith(Path.Combine("Pages", "Guide.razor"), StringComparison.OrdinalIgnoreCase));
            surfaces.Should().Contain(f => f.EndsWith(Path.Combine("docs", "_includes", "head-custom.html"), StringComparison.OrdinalIgnoreCase));
            surfaces.Count(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)).Should().BeGreaterThan(50, "the Pages/Components walk ran");

            var bad = Offenders(root, surfaces, out var claimLines);
            _out.WriteLine($"{surfaces.Count} surfaces, {claimLines} footprint-claim lines, {bad.Count} unqualified");
            foreach (var b in bad) _out.WriteLine(b);
            claimLines.Should().BeGreaterThan(0, "liveness: the qualified claims (Guide lede, README) are scanned");
            bad.Should().BeEmpty("an unqualified footprint claim is false while Full Diagnostics installs procedures and tables in master (INV-FP1)");
        }

        /// <summary>The tripwire's own rule, pinned on the sentences it was built from.</summary>
        [Theory]
        [InlineData("assessment &mdash; read-only, nothing installed, no footprint left behind.", false)]
        [InlineData("Running an assessment installs nothing on the SQL Server and changes no schema.", false)]
        [InlineData("No writes, no schema changes, no agent on the SQL Server. Connect, scan, leave.", false)]
        [InlineData("The remediation pages under <strong>Apply</strong> are the only surfaces that write", false)]
        [InlineData("The health checks are read-only and install nothing on the server.", true)]
        [InlineData("Every check is read-only against DMVs, no agent, no schema change.", true)]
        [InlineData("nothing installed on the target for the read path", true)]
        public void The_rule_flags_the_claims_it_was_built_from(string line, bool passes)
        {
            Claim.IsMatch(line).Should().BeTrue("each specimen is a footprint claim");
            Qualifier.IsMatch(line).Should().Be(passes);
        }

        /// <summary>A document that lists the opt-in write paths (it says "write paths" and names the Query Executor) names
        /// Full Diagnostics too (review F3: four write-path lists left it out). Character tripwire, same caveat.</summary>
        [Fact]
        public void Every_write_path_list_names_Full_Diagnostics()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var lists = Surfaces(root)
                .Where(f => !string.Equals(Path.GetFileName(f), "CHANGELOG.md", StringComparison.OrdinalIgnoreCase))
                .Select(f => (File: f, Text: File.ReadAllText(f)))
                .Where(x => Regex.IsMatch(x.Text, @"write[- ]paths", RegexOptions.IgnoreCase) && x.Text.Contains("Query Executor", StringComparison.Ordinal))
                .ToList();
            foreach (var l in lists) _out.WriteLine(Path.GetRelativePath(root, l.File));
            lists.Should().Contain(x => Path.GetFileName(x.File) == "README.md", "liveness: README.md carries the write-paths table");
            lists.Where(x => !x.Text.Contains("Full Diagnostics", StringComparison.Ordinal))
                .Select(x => Path.GetRelativePath(root, x.File)).Should().BeEmpty("every write-path list names Full Diagnostics (INV-FP1)");
        }
    }
}
