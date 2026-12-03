/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The rule of gate finding F2 as a CLASS (lane antigravity-waves-1-7-land, re-gate finding A3R-MUT-2; ruling
    /// A3-2-R2 named two sites, this names the set).
    ///
    /// <para><b>INVARIANT.</b> Every product SQL text that joins per-file rows to the per-folder volume CTE
    /// <c>vols</c> (<c>VolumeStatsSql.FolderRepresentativesCte</c>) carries the HASH hint on that join:
    /// <c>HASH JOIN vols</c>, never a plain join and never another hint. The hint makes the server build <c>vols</c>
    /// once; with a plain join SQL Server 2022 ran it again for every file row, so the cost grew with the square of
    /// the file count (gate A3, finding F2). A text that only aggregates over <c>vols</c> (<c>FROM vols</c>:
    /// disk_space_low, instance.disk_space, CapacityCollector, CapacityPlanning) joins nothing to it and is not in
    /// the set.</para>
    ///
    /// <para><b>TRIPWIRE, stated plainly.</b> The SITES are enumerated from structure by
    /// <see cref="ProductSqlTexts.ReadAll"/> (Roslyn syntax trees of the product's C#, the Razor-generated C#, a JSON
    /// parse of the three Config files it lists, and the whole .sql files of scripts, BPScripts and ConfigScripts).
    /// Whether a text joins <c>vols</c>, and whether the join carries the hint, is read from its CHARACTERS, comments
    /// removed: the word JOIN followed by the name <c>vols</c>. That part is a tripwire, not the guarantee. It does
    /// not see a join written another way (a comma join, an APPLY), <c>vols</c> as the LEFT input of a join
    /// (<c>FROM vols JOIN ...</c>), a derived table over <c>vols</c>, a name that comes from a constant, a quoted
    /// name (<c>"vols"</c>), the same CTE under another name, or SQL assembled at run time from parts. It does not
    /// see SQL in files the enumerator does not read: <c>Config/script-configurations.json</c> (run by
    /// DiagnosticScriptRunner), <c>Data/Services/Portal/Export/identity_manifest.sql</c>,
    /// <c>Deploy/PerformanceMonitor_db/install/*.sql</c>, and a <c>.sql</c> file in a SUBFOLDER of scripts, BPScripts
    /// or ConfigScripts. None of those files and none of those forms holds a join of <c>vols</c> today (measured at
    /// the lane's re-check, 2026-12-02). What the hint does on a server is not proved here: the lane's gate timed
    /// both readers on SQL Server 2017 and 2022.</para>
    /// </summary>
    internal static class VolsHashJoinRule
    {
        private static readonly Regex JoinOfVols =
            new(@"(?<hint>\bHASH\s+)?\bJOIN\s+\[?vols\]?(?![\w\]])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Every join of <c>vols</c> in the text: where it is, and whether HASH stands right before JOIN.</summary>
        internal static List<(int Index, bool Hashed)> Joins(string sql) =>
            JoinOfVols.Matches(sql).Cast<Match>().Select(m => (Index: m.Index, Hashed: m.Groups["hint"].Success)).ToList();

        internal static bool IsJoiner(ProductSqlText text) => Joins(text.Sql).Count > 0;

        internal static List<string> Judge(IEnumerable<ProductSqlText> texts, List<string> seen)
        {
            var problems = new List<string>();
            foreach (var text in texts.Where(IsJoiner))
            {
                var joins = Joins(text.Sql);
                var plain = joins.Count(j => !j.Hashed);
                seen.Add($"{text.Site}: {joins.Count} join(s) of vols, {plain} without the HASH hint");
                if (plain > 0)
                    problems.Add($"JOIN OF vols WITHOUT THE HASH HINT {text.Site}: {plain} of the {joins.Count} join(s) of vols in this text "
                                 + "do not read HASH JOIN vols. Write LEFT HASH JOIN vols, as DiskHeadroomReader.Sql does: the hint makes the "
                                 + "server build the per-folder volume read once, where a plain join let SQL Server 2022 run it again for "
                                 + "every file row. Text: " + SqlScan.Clip(text.Sql));
            }

            return problems;
        }
    }

    /// <summary>
    /// THE CENSUS of re-gate finding A3R-MUT-2 (the rule and its limits: <see cref="VolsHashJoinRule"/>). The texts are
    /// FOUND, not listed: every SQL-bearing text <see cref="ProductSqlTexts.ReadAll"/> returns that joins <c>vols</c>.
    /// The sites come from STRUCTURE; that a text joins <c>vols</c> is read from its CHARACTERS ("JOIN vols"), so this
    /// is a TRIPWIRE, not the guarantee, as <see cref="VolsHashJoinRule"/> says. No count is pinned: the two per-file
    /// readers of today, DiskHeadroomReader.Sql and the Disk IO inventory statement, are the liveness controls.
    /// </summary>
    public sealed class VolsHashJoinCensusTests
    {
        /// <summary>The two per-file readers that join vols today: the file, and how the enumerator names the member.</summary>
        private static readonly (string File, string Member)[] Known =
        {
            ("Data/Services/ChangeVerification/ChangeVerificationReaders.cs", "DiskHeadroomReader.Sql"),
            ("Data/Services/DiskIoService.cs", "DiskIoService.GetInventoryAsync"),
        };

        private readonly ITestOutputHelper _out;

        public VolsHashJoinCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Every_text_that_joins_vols_carries_the_hash_hint()
        {
            var texts = ProductSqlTexts.ReadAll(_out, "the SQL texts the vols hash-join census reads (Razor pages come from a Release build only)");

            var seen = new List<string>();
            var problems = VolsHashJoinRule.Judge(texts, seen);
            foreach (var line in seen.OrderBy(s => s, StringComparer.Ordinal)) _out.WriteLine("JOINS vols " + line);

            // Liveness: both readers are found. The enumerator reads the product's .cs files from disk, whatever the
            // build profile compiles, so no profile excuses a missing file: a file that is not on disk FAILS and is
            // named (round A3-6, ruling A36C-3).
            var root = RawPassedScan.RepoRoot().FullName;
            var joiners = texts.Where(VolsHashJoinRule.IsJoiner).ToList();
            var found = 0;
            foreach (var (file, member) in Known)
            {
                Assert.True(File.Exists(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar))),
                    $"liveness: {file} is not in this tree (renamed, moved or deleted), so {member} cannot be found");

                Assert.True(joiners.Any(t => t.File == file && t.Member == member),
                    $"liveness: {file}::{member} was not found among the texts that join vols; the enumerator is blind to it, or the join was "
                    + "written another way and this tripwire no longer sees it");
                found++;
            }

            Assert.True(found > 0, "liveness: neither per-file reader that joins vols is in this tree, so the census read nothing it knows");
            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        private static ProductSqlText Text(string sql) => new("a.cs", "T.M", ProductSqlTexts.KindCs, sql, 1);

        private static List<string> Judge(string sql) => VolsHashJoinRule.Judge(new[] { Text(sql) }, new List<string>());

        [Fact]
        public void Control_a_plain_join_of_vols_is_named_and_a_text_that_only_aggregates_over_vols_is_not_in_the_set()
        {
            const string head = "WITH {?} SELECT mf.name, v.available_bytes FROM dirs AS d INNER JOIN sys.master_files AS mf ON mf.file_id = d.file_id ";

            // The form the two readers hold, and the same join in other letter case, spacing and brackets.
            Assert.Empty(Judge(head + "LEFT HASH JOIN vols AS v ON v.dir_key = d.dir_key WHERE d.is_online = 1;"));
            Assert.Empty(Judge(head + "left hash  join [vols] v on v.dir_key = d.dir_key;"));

            // A plain join, an inner join and another hint are each named.
            Assert.Contains("JOIN OF vols WITHOUT THE HASH HINT", Assert.Single(Judge(head + "LEFT JOIN vols AS v ON v.dir_key = d.dir_key;")));
            Assert.Single(Judge(head + "INNER JOIN vols AS v ON v.dir_key = d.dir_key;"));
            Assert.Single(Judge(head + "LEFT LOOP JOIN vols AS v ON v.dir_key = d.dir_key;"));
            Assert.Single(Judge(head + "LEFT JOIN\r\n    vols AS v ON v.dir_key = d.dir_key;"));

            // One hinted join does not excuse a plain one in the same text.
            Assert.Single(Judge(head + "LEFT HASH JOIN vols AS v ON v.dir_key = d.dir_key LEFT JOIN vols AS w ON w.dir_key = d.dir_key;"));

            // Not in the set: an aggregate over vols, the Form F names, a longer name, and a join inside a comment.
            foreach (var notAJoin in new[]
                     {
                         "WITH {?} SELECT MIN(v.available_bytes) FROM vols AS v;",
                         "SELECT 1 FROM @f f LEFT JOIN filevols v ON v.file_id = f.fileid;",
                         "SELECT 1 FROM fdirs AS d LEFT JOIN fvols AS v ON v.dir_key = d.dir_key;",
                         "SELECT 1 FROM dirs AS d LEFT JOIN vols2 AS v ON v.dir_key = d.dir_key;",
                         "SELECT 1 FROM dirs AS d -- LEFT JOIN vols AS v\r\nWHERE d.is_online = 1;",
                     })
            {
                Assert.False(VolsHashJoinRule.IsJoiner(Text(notAJoin)), "taken for a join of vols: " + notAJoin);
                Assert.Empty(Judge(notAJoin));
            }
        }
    }
}
