/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The rule of class K9, Invariant B, shared by the whole-product census and the shipped-body test below.
    ///
    /// <para><b>INVARIANT (K9-B, lane antigravity-waves-1-7-land; bundle-app-review-verified-fixes m5, I5).</b>
    /// Every shipped SQL that splits a server file path at its last separator works for <c>C:\d\x.mdf</c>,
    /// <c>/var/opt/mssql/data/x.mdf</c>, <c>https://acct/c/x.mdf</c> and a name with no separator. The only split
    /// forms are <c>VolumeStatsSql.FileNameOf(column)</c> and <c>VolumeStatsSql.FolderWithSeparatorOf(column)</c>
    /// (<c>VolumeStatsSql.DirKeyExpr</c> is built from the second): they read a slash as a backslash and append one
    /// backslash before the search, so CHARINDEX never returns 0 and no length goes negative (the old
    /// backslash-only <c>RIGHT(x, CHARINDEX(N'\', REVERSE(x)) - 1)</c> raises Msg 536 on a Linux path). Any other
    /// split holds a row on <see cref="Exempt"/> with a true reason.</para>
    ///
    /// <para><b>WHAT A SPLIT IS, and the TRIPWIRE limit.</b> The SITES are enumerated from structure
    /// (<see cref="ProductSqlTexts"/>). A split is then found in the text's CHARACTERS, comments removed: a
    /// <c>CHARINDEX</c> of a one-character backslash or slash literal over <c>REVERSE(...)</c>. It is safe when it
    /// lies inside the text one of the two shared forms produces for the column it names. A path cut another way
    /// (PARSENAME, a fixed LEFT, a split written without REVERSE) is not seen. That part is a tripwire, not the
    /// guarantee. The same shape also splits things that are no file path (a login name, an instance name): each
    /// has an exempt row that says so, so a new split of any kind is looked at once.</para>
    /// </summary>
    internal static class PathSplitRule
    {
        /// <summary>One exemption: a split in <paramref name="File"/> whose REVERSE argument is exactly
        /// <paramref name="ReverseArgument"/> (every split of the file when it is empty). Keyed on the statement's
        /// own text, never on an ordinal or a line.</summary>
        internal sealed record Exemption(string File, string ReverseArgument, string Why);

        internal static readonly IReadOnlyList<Exemption> Exempt = new[]
        {
            new Exemption("Data/Services/ChangePlan/ChangePlanProbes.cs", "mf.physical_device_name",
                "the folder of a database's last disk log backup, from msdb.dbo.backupmediafamily: the statement's own WHERE keeps only "
                + "device_type = 2 rows where CHARINDEX(N'\\', mf.physical_device_name) > 0, so the split never sees a name with no backslash."),
            new Exemption("Data/Services/LiveSessionSampler.cs", @"REPLACE(m.physical_name, N''/'', N''\'')",
                "the Live Timeline tick batch, the reference reader: it reads a slash as a backslash, FILESTREAM and URL files take their own "
                + "key first, and with no separator CHARINDEX is 0 so LEFT returns the whole name (no negative length). It sits inside "
                + "doubled-quote dynamic SQL, so the shared text cannot appear in it verbatim."),
            new Exemption("scripts/SQLDBA.ORG.sp_triage.sql", @"REPLACE(src.p, N''/'', N''\'')",
                "the anonymise map (inside dynamic SQL): a path and its parent folder. It reads a slash as a backslash, and with no separator "
                + "CHARINDEX is 0 so LEFT returns the whole value (no negative length)."),
            new Exemption("scripts/SQLDBA.ORG.sp_triage.sql", @"REPLACE(src.p, N'/', N'\')",
                "the anonymise map (static SQL): the same form as the row above."),
            new Exemption("scripts/SQLDBA.ORG.sp_triage.sql", @"REPLACE(f.physical_device_name, N''/'', N''\'')",
                "the anonymise map's backup device folders: the same slash-reading form; with no separator LEFT returns the whole name."),
            new Exemption("scripts/SQLDBA.ORG.sp_triage.sql", "m.Base",
                "not a file path: the user part of a DOMAIN\\user login name in the anonymise map; the statement's WHERE keeps only names "
                + "that hold a backslash (CHARINDEX(N'\\', m.Base) > 0)."),
            new Exemption("scripts/SQLDBA.ORG.sp_triage.sql", "@@SERVERNAME",
                "not a file path: the instance part of a named instance (HOST\\INSTANCE), in the branch that runs only for a named instance."),

            new Exemption("BPScripts/01. MaintenanceSolution.sql", "", "third-party script (the SQL Server Maintenance Solution), kept as published."),
            new Exemption("BPScripts/Install-All-Scripts.sql", "", "third-party script bundle, kept as published (lane brief K9)."),
            new Exemption("scripts/Check_BP_Servers.sql", "", "third-party script, kept as published (lane brief K9)."),
            new Exemption("scripts/sp_PerfCheck.sql", "", "third-party script, kept as published (lane brief K9)."),
        };

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        /// <summary>CHARINDEX of a backslash or slash literal over REVERSE(. One or two quotes: dynamic SQL doubles them.</summary>
        private static readonly Regex Split = new(@"CHARINDEX\s*\(\s*N?'{1,2}[\\/]'{1,2}\s*,\s*REVERSE\s*\(", Options);

        /// <summary>The column a shared form was written for: <c>REVERSE(REPLACE(column, N'/', N'\'))</c>.</summary>
        private static readonly Regex SharedColumn = new(@"REVERSE\(REPLACE\(([^,()]+), N'/', N'\\'\)\)", RegexOptions.CultureInvariant);

        internal sealed record Occurrence(int Index, string ReverseArgument, bool Safe);

        internal static List<Occurrence> Occurrences(string sql)
        {
            var matches = Split.Matches(sql).Cast<Match>().ToList();
            if (matches.Count == 0) return new List<Occurrence>();

            var shared = new List<(int Start, int End)>();
            foreach (var column in SharedColumn.Matches(sql).Cast<Match>().Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal))
            {
                shared.AddRange(SqlScan.Spans(sql, SharedVolumeSql.FileNameOf(column)));
                shared.AddRange(SqlScan.Spans(sql, SharedVolumeSql.FolderWithSeparatorOf(column)));
            }

            return matches
                .Select(m => new Occurrence(m.Index, SqlScan.BalancedArgument(sql, m.Index + m.Length), SqlScan.Inside(shared, m.Index)))
                .ToList();
        }

        private static Exemption? ExemptionOf(string file, Occurrence o, IReadOnlyList<Exemption> exempt) =>
            exempt.FirstOrDefault(e => e.File == file && (e.ReverseArgument.Length == 0 || e.ReverseArgument == o.ReverseArgument));

        internal static List<string> Judge(IEnumerable<ProductSqlText> texts, IReadOnlyList<Exemption> exempt, List<string> seen)
        {
            var problems = new List<string>();
            foreach (var text in texts)
            {
                foreach (var o in Occurrences(text.Sql))
                {
                    if (o.Safe) { seen.Add($"{text.Site}: REVERSE({o.ReverseArgument}): the shared form"); continue; }

                    var exemption = ExemptionOf(text.File, o, exempt);
                    if (exemption != null) { seen.Add($"{text.Site}: REVERSE({o.ReverseArgument}): EXEMPT: {exemption.Why}"); continue; }

                    seen.Add($"{text.Site}: REVERSE({o.ReverseArgument}): OWN SPLIT");
                    problems.Add($"OWN PATH SPLIT {text.Site}: CHARINDEX of a separator over REVERSE({o.ReverseArgument}) is not one of the shared forms. "
                                 + "Use VolumeStatsSql.FileNameOf(column) for the file name, VolumeStatsSql.FolderWithSeparatorOf(column) for the folder, "
                                 + "or VolumeStatsSql.DirKeyExpr for a folder key over sys.master_files: they work for a Windows path, a Linux path, a URL "
                                 + "and a name with no separator. If this is not a file path, or is third-party text, add a row to PathSplitRule.Exempt "
                                 + "with the reason.");
                }
            }

            return problems;
        }

        /// <summary>Exemptions that match no split in <paramref name="texts"/>.</summary>
        internal static List<string> StaleExemptions(IReadOnlyCollection<ProductSqlText> texts, IReadOnlyList<Exemption> exempt, Func<string, bool> inScope)
        {
            var unsafeSplits = texts.SelectMany(t => Occurrences(t.Sql).Where(o => !o.Safe).Select(o => (t.File, o.ReverseArgument))).ToList();
            return exempt.Where(e => inScope(e.File))
                .Where(e => !unsafeSplits.Any(s => s.File == e.File && (e.ReverseArgument.Length == 0 || e.ReverseArgument == s.ReverseArgument)))
                .Select(e => $"STALE EXEMPTION {e.File} [{e.ReverseArgument}]: PathSplitRule.Exempt names it and no such split was found there. "
                             + "Delete the row, or correct it.")
                .ToList();
        }
    }

    /// <summary>
    /// THE WHOLE-PRODUCT CENSUS of class K9, Invariant B (the rule and its limits: <see cref="PathSplitRule"/>). Scope:
    /// every product <c>.cs</c> file, every Razor page, the Config JSON files, scripts/*.sql, BPScripts/*.sql and
    /// ConfigScripts/*.sql. No count is pinned; named splits are the liveness controls.
    /// The SITES are read from STRUCTURE (<see cref="ProductSqlTexts"/>: Roslyn syntax trees, Razor-generated C#, a
    /// JSON parse, whole .sql files). Whether a text splits a path, and how, is read from its CHARACTERS: that part is
    /// a TRIPWIRE, not the guarantee, as <see cref="PathSplitRule"/> says.
    /// </summary>
    public sealed class PhysicalNameSplitCensusTests
    {
        private readonly ITestOutputHelper _out;

        public PhysicalNameSplitCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Every_split_of_a_server_file_path_is_the_shared_separator_safe_form_or_is_exempt_with_a_reason()
        {
            var texts = ProductSqlTexts.ReadAll(_out, "the SQL texts the path-split census reads (Razor pages come from a Release build only)");

            var seen = new List<string>();
            var problems = PathSplitRule.Judge(texts, PathSplitRule.Exempt, seen);
            problems.AddRange(PathSplitRule.StaleExemptions(texts, PathSplitRule.Exempt, _ => true));
            foreach (var line in seen.OrderBy(s => s, StringComparer.Ordinal)) _out.WriteLine("SPLIT " + line);

            foreach (var kind in new[] { ProductSqlTexts.KindCs, ProductSqlTexts.KindJson, ProductSqlTexts.KindSql })
                Assert.True(texts.Any(t => t.Kind == kind && PathSplitRule.Occurrences(t.Sql).Count > 0),
                    $"liveness: no separator split was found in any {kind} source");

            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        private static ProductSqlText Text(string file, string sql) => new(file, "T.M", ProductSqlTexts.KindCs, sql, 1);

        private static readonly IReadOnlyList<PathSplitRule.Exemption> NoExemptions = Array.Empty<PathSplitRule.Exemption>();

        [Fact]
        public void Control_a_backslash_only_split_is_named_and_the_shared_forms_are_not()
        {
            // The m5 defect, verbatim: Msg 536 on a path with no backslash.
            const string m5 = @"SELECT RIGHT(mf.physical_name, CHARINDEX(N'\', REVERSE(mf.physical_name)) - 1) AS [File] FROM sys.master_files mf;";
            Assert.Contains("OWN PATH SPLIT", Assert.Single(PathSplitRule.Judge(new[] { Text("a.cs", m5) }, NoExemptions, new List<string>())));

            var fileName = "SELECT " + SharedVolumeSql.FileNameOf("mf.physical_name") + " AS [File] FROM sys.master_files mf;";
            var folder = "SELECT @p = " + SharedVolumeSql.FolderWithSeparatorOf("path") + " + N'log.trc' FROM sys.traces;";
            var dirKey = "SELECT " + SharedVolumeSql.DirKeyExpr + " AS dir_key FROM sys.master_files AS mf;";
            Assert.Empty(PathSplitRule.Judge(new[] { Text("a.cs", fileName), Text("a.cs", folder), Text("a.cs", dirKey) }, NoExemptions, new List<string>()));
            Assert.Single(PathSplitRule.Occurrences(fileName));

            // A shared form for one column does not bless an own split of another column in the same text.
            Assert.Contains("REVERSE(mf.physical_name)", Assert.Single(PathSplitRule.Judge(new[] { Text("a.cs", folder + " " + m5) }, NoExemptions, new List<string>())));

            // Slash-reading but with no appended separator is not the shared form (it holds no guard of its own).
            const string noGuard = @"SELECT LEFT(p, LEN(p) - CHARINDEX(N'\', REVERSE(REPLACE(p, N'/', N'\')))) FROM t;";
            Assert.Single(PathSplitRule.Judge(new[] { Text("a.cs", noGuard) }, NoExemptions, new List<string>()));

            // An exemption is keyed on the REVERSE argument; a stale one is named.
            var exempt = new[] { new PathSplitRule.Exemption("a.cs", "mf.physical_name", "control") };
            Assert.Empty(PathSplitRule.Judge(new[] { Text("a.cs", m5) }, exempt, new List<string>()));
            Assert.Single(PathSplitRule.Judge(new[] { Text("a.cs", noGuard) }, exempt, new List<string>()));
            Assert.Contains("STALE EXEMPTION", Assert.Single(PathSplitRule.StaleExemptions(new[] { Text("a.cs", noGuard) }, exempt, _ => true)));
        }
    }

    /// <summary>
    /// K9-B, THE SHIPPED BODIES THIS LANE'S STAGE A1 CHANGED: panels corr.io_latency (m5) and dbh.file_growth_7d in
    /// Config/dashboard-config.json, and two statements in ConfigScripts/Review and Undo Last Apply.sql. Same rule as
    /// the census above (<see cref="PathSplitRule"/>), over the Config JSON files, the ConfigScripts folder and
    /// scripts/SQLDBA.ORG.sp_triage.sql only, so it is red before the change and green after it whatever the C# readers
    /// do. At the lane's base all four were backslash-only: the panel's RIGHT raised Msg 536 on a Linux path, and the
    /// three folder forms returned the whole path instead of its folder.
    /// </summary>
    public sealed class PhysicalNameSplitShippedBodyTests
    {
        private readonly ITestOutputHelper _out;

        public PhysicalNameSplitShippedBodyTests(ITestOutputHelper output) => _out = output;

        private static bool InScope(string file) =>
            file.StartsWith("Config/", StringComparison.Ordinal)
            || file.StartsWith("ConfigScripts/", StringComparison.Ordinal)
            || file == "scripts/SQLDBA.ORG.sp_triage.sql";

        private static List<ProductSqlText> Shipped() => ProductSqlTexts.ReadShippedFiles().Where(t => InScope(t.File)).ToList();

        [Fact]
        public void Every_split_in_the_shipped_config_bodies_and_config_scripts_is_separator_safe()
        {
            var texts = Shipped();
            var seen = new List<string>();
            var problems = PathSplitRule.Judge(texts, PathSplitRule.Exempt, seen);
            problems.AddRange(PathSplitRule.StaleExemptions(texts, PathSplitRule.Exempt, InScope));
            foreach (var line in seen) _out.WriteLine("SPLIT " + line);
            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        /// <summary>Each changed statement, by name, holds the shared form for its column.</summary>
        [Theory]
        [InlineData("Config/dashboard-config.json::correlation/corr.io_latency:sqlServer", "FileNameOf", "mf.physical_name")]
        [InlineData("Config/dashboard-config.json::livedbhealth/dbh.file_growth_7d:sqlServer", "FolderWithSeparatorOf", "path")]
        [InlineData("ConfigScripts/Review and Undo Last Apply.sql", "FolderWithSeparatorOf", "physical_name")]
        [InlineData("ConfigScripts/Review and Undo Last Apply.sql", "FolderWithSeparatorOf", "@trc")]
        public void A_changed_statement_holds_the_shared_form(string key, string form, string column)
        {
            var text = Shipped().SingleOrDefault(t => t.Key == key);
            Assert.True(text != null, $"liveness: {key} was not found among the shipped texts");
            var expected = form == "FileNameOf" ? SharedVolumeSql.FileNameOf(column) : SharedVolumeSql.FolderWithSeparatorOf(column);
            Assert.Contains(expected, text!.Sql, StringComparison.Ordinal);
        }
    }
}
