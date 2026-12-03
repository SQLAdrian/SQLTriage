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
    /// The rule of class K9, Invariant A, shared by the whole-product census and the shipped-body test below.
    ///
    /// <para><b>INVARIANT (K9-A, lane antigravity-waves-1-7-land; queue item volume-stats-read-per-file-class).</b>
    /// Every product SQL text that calls <c>sys.dm_os_volume_stats</c> calls it ONCE PER FOLDER through the one
    /// text in <c>Data/Services/VolumeStatsSql.cs</c>, with the folder's representative picked from ONLINE
    /// databases and files (ruling K9-R1), or holds a row on <see cref="Exempt"/> with a true reason. Three forms
    /// meet it: (1) the text holds <c>VolumeStatsSql.FolderRepresentativesCte</c> verbatim (a sys.master_files
    /// reader); (2) it holds <c>VolumeStatsSql.CursorFolderVolumesCte</c> verbatim (Form F: the space alerts whose
    /// file list is the cursor table <c>@f</c>); (3) a shipped <c>.sql</c> script that builds its own file list
    /// holds <c>VolumeStatsSql.DirKeyExpr</c> verbatim, numbers the files of each <c>dir_key</c> and makes exactly
    /// one call. In forms 1 and 2 EVERY call in the text must lie inside the shared text, so a second per-file
    /// query beside a deduplicated one fails (W4-11). A C# reader composes the constants into its statement; its
    /// own literal then holds no call and it is not a reader here at all.</para>
    ///
    /// <para><b>TRIPWIRE, stated plainly.</b> The SITES are enumerated from structure
    /// (<see cref="ProductSqlTexts"/>: Roslyn syntax trees, Razor through RazorGeneratedSources, a JSON parse, whole
    /// .sql files). Whether a text calls the function, and whether it holds the shared text, is read from its
    /// CHARACTERS, comments removed. It does not prove the statement is correct SQL, and a call assembled at run
    /// time from parts is not seen. That part is a tripwire, not the guarantee; the lane's gate runs each changed
    /// statement on SQL Server 2017 and 2022.</para>
    /// </summary>
    internal static class VolumeStatsRule
    {
        /// <summary>The shared thing itself: its texts are the rule, not readers of it.</summary>
        internal const string SharedFile = "Data/Services/VolumeStatsSql.cs";

        /// <summary>One exemption: a reader in <paramref name="File"/> whose text holds <paramref name="Fragment"/>
        /// (every reader of the file when the fragment is empty). Keyed on the statement's own text, never on an
        /// ordinal or a line.</summary>
        internal sealed record Exemption(string File, string Fragment, string Why);

        internal static readonly IReadOnlyList<Exemption> Exempt = new[]
        {
            new Exemption("Data/Services/ChangePlan/ChangePlanProbes.cs", "WHERE mf.database_id = 2 AND mf.name = @name",
                "one file by name: the tempdb volume-room probe reads the volume of ONE tempdb file (mf.database_id = 2 AND mf.name = @name), "
                + "so there is no second file to deduplicate against."),
            new Exemption("Data/Services/LiveSessionSampler.cs", "FROM sys.dm_os_volume_stats(@d, @g) AS vs",
                "the Live Timeline tick batch, the reference reader this class was modelled on: one call per folder inside a loop bounded "
                + "by @vol_max, ONLINE databases and files only, FILESTREAM and URL files on their own key, each call in its own TRY/CATCH. "
                + "It sits inside doubled-quote dynamic SQL, so the shared text cannot appear in it verbatim."),
            new Exemption("Config/ruleset.json", "",
                "Microsoft's SQL Assessment ruleset (the file's own \"name\": \"Microsoft ruleset\"), kept as published: four probes call the "
                + "function per file (one of them over the current database's files only). They run when an operator runs a Vulnerability "
                + "Assessment, not on a monitoring timer."),
            new Exemption("scripts/Check_BP_Servers.sql", "", "third-party script, kept as published (lane brief K9)."),
            new Exemption("scripts/sp_Blitz.sql", "", "third-party script (sp_Blitz), kept as published (lane brief K9)."),
            new Exemption("BPScripts/Install-All-Scripts.sql", "", "third-party script bundle, kept as published (lane brief K9)."),
        };

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        private static readonly Regex CallName = new(@"dm_os_volume_stats\s*\(", Options);

        private static readonly Regex NumbersEachFolder =
            new(@"ROW_NUMBER\s*\(\s*\)\s+OVER\s*\(\s*PARTITION\s+BY\s+\w+\.dir_key\b", Options);

        /// <summary>Where the text CALLS the function: the name, a parenthesis and two arguments. A message that
        /// only names the function ("... sys.dm_os_volume_stats (expected on Azure SQL DB)") is not a call.</summary>
        internal static List<int> Calls(string sql) =>
            CallName.Matches(sql).Cast<Match>()
                .Where(m => SqlScan.BalancedArgument(sql, m.Index + m.Length).Contains(','))
                .Select(m => m.Index).ToList();

        internal static bool IsReader(ProductSqlText text) => Calls(text.Sql).Count > 0;

        private static Exemption? ExemptionOf(ProductSqlText text, IReadOnlyList<Exemption> exempt) =>
            exempt.FirstOrDefault(e => e.File == text.File && (e.Fragment.Length == 0 || text.Sql.Contains(e.Fragment, StringComparison.Ordinal)));

        /// <summary>Which of the three forms a reader text has, or null.</summary>
        internal static string? FormOf(string sql, string masterFilesCte, string cursorCte, string dirKey)
        {
            var calls = Calls(sql);
            var shared = SqlScan.Spans(sql, masterFilesCte).Concat(SqlScan.Spans(sql, cursorCte)).ToList();
            if (shared.Count > 0 && calls.All(c => SqlScan.Inside(shared, c)))
                return SqlScan.Spans(sql, masterFilesCte).Count > 0 ? "FolderRepresentativesCte" : "CursorFolderVolumesCte";
            if (calls.Count == 1 && sql.Contains(dirKey, StringComparison.Ordinal) && NumbersEachFolder.IsMatch(sql))
                return "script: DirKeyExpr, one call per dir_key";
            return null;
        }

        internal static List<string> Judge(IEnumerable<ProductSqlText> texts, IReadOnlyList<Exemption> exempt, List<string> seen)
        {
            var masterFilesCte = SharedVolumeSql.FolderRepresentativesCte;
            var cursorCte = SharedVolumeSql.CursorFolderVolumesCte;
            var dirKey = SharedVolumeSql.DirKeyExpr;

            var problems = new List<string>();
            foreach (var text in texts.Where(IsReader))
            {
                if (text.File == SharedFile) { seen.Add($"{text.Site}: the shared text"); continue; }

                var exemption = ExemptionOf(text, exempt);
                if (exemption != null) { seen.Add($"{text.Site}: EXEMPT: {exemption.Why}"); continue; }

                var form = FormOf(text.Sql, masterFilesCte, cursorCte, dirKey);
                if (form != null) { seen.Add($"{text.Site}: {form}"); continue; }

                seen.Add($"{text.Site}: PER FILE");
                problems.Add($"PER-FILE VOLUME READ {text.Site}: this text calls sys.dm_os_volume_stats ({Calls(text.Sql).Count} call(s)) and not "
                             + "through Data/Services/VolumeStatsSql.cs. Compose VolumeStatsSql.FolderRepresentativesCte into the statement (a "
                             + "sys.master_files reader) or VolumeStatsSql.CursorFolderVolumesCte (the @f cursor form), so the function runs once "
                             + "per folder and the folder's representative is an ONLINE file of an ONLINE database; or, for a reader that is truly "
                             + "one file or third-party text, add a row to VolumeStatsRule.Exempt with the reason. Text: " + SqlScan.Clip(text.Sql));
            }

            return problems;
        }

        /// <summary>Exemptions that match no reader in <paramref name="texts"/>.</summary>
        internal static List<string> StaleExemptions(IReadOnlyCollection<ProductSqlText> texts, IReadOnlyList<Exemption> exempt, Func<string, bool> inScope)
        {
            var readers = texts.Where(IsReader).ToList();
            return exempt.Where(e => inScope(e.File))
                .Where(e => !readers.Any(t => t.File == e.File && (e.Fragment.Length == 0 || t.Sql.Contains(e.Fragment, StringComparison.Ordinal))))
                .Select(e => $"STALE EXEMPTION {e.File} [{e.Fragment}]: VolumeStatsRule.Exempt names it and no text there calls "
                             + "sys.dm_os_volume_stats with that fragment. Delete the row, or correct it.")
                .ToList();
        }
    }

    /// <summary>
    /// THE WHOLE-PRODUCT CENSUS of class K9, Invariant A (the rule and its limits: <see cref="VolumeStatsRule"/>). Per
    /// SQL text, not per file (W4-11); Config JSON and shipped .sql files are in scope (W4-04, ruling R6). No count is
    /// pinned; named readers are the liveness controls.
    /// The SITES are read from STRUCTURE (<see cref="ProductSqlTexts"/>: Roslyn syntax trees, Razor-generated C#, a
    /// JSON parse, whole .sql files). Whether a text calls the function, and whether it holds the shared text, is read
    /// from its CHARACTERS: that part is a TRIPWIRE, not the guarantee, as <see cref="VolumeStatsRule"/> says.
    /// </summary>
    public sealed class VolumeStatsPerFolderCensusTests
    {
        private readonly ITestOutputHelper _out;

        public VolumeStatsPerFolderCensusTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Every_volume_stats_reader_calls_it_once_per_folder_through_the_shared_text_or_is_exempt_with_a_reason()
        {
            var texts = ProductSqlTexts.ReadAll(_out, "the SQL texts the volume-stats census reads (Razor pages come from a Release build only)");

            var seen = new List<string>();
            var problems = VolumeStatsRule.Judge(texts, VolumeStatsRule.Exempt, seen);
            problems.AddRange(VolumeStatsRule.StaleExemptions(texts, VolumeStatsRule.Exempt, _ => true));
            foreach (var line in seen.OrderBy(s => s, StringComparer.Ordinal)) _out.WriteLine("READER " + line);

            var readers = texts.Where(VolumeStatsRule.IsReader).ToList();
            Assert.True(readers.Count(r => r.File == VolumeStatsRule.SharedFile) >= 2,
                "liveness: the two shared texts in Data/Services/VolumeStatsSql.cs were not both found as readers; the C# half of the enumerator is blind");
            foreach (var kind in new[] { ProductSqlTexts.KindCs, ProductSqlTexts.KindJson, ProductSqlTexts.KindSql })
                Assert.True(readers.Any(r => r.Kind == kind), $"liveness: no caller of sys.dm_os_volume_stats was found in any {kind} source");

            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        private static ProductSqlText Text(string file, string sql) => new(file, "T.M", ProductSqlTexts.KindCs, sql, 1);

        private static readonly IReadOnlyList<VolumeStatsRule.Exemption> NoExemptions = Array.Empty<VolumeStatsRule.Exemption>();

        [Fact]
        public void Control_a_per_file_read_is_named_and_a_second_per_file_query_beside_the_shared_text_is_too()
        {
            const string perFile = "SELECT v.available_bytes FROM sys.master_files AS mf CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) AS v;";
            var shared = "WITH " + SharedVolumeSql.FolderRepresentativesCte + " SELECT MIN(v.available_bytes) FROM vols AS v;";

            Assert.Contains("PER-FILE VOLUME READ", Assert.Single(VolumeStatsRule.Judge(new[] { Text("a.cs", perFile) }, NoExemptions, new List<string>())));
            Assert.Empty(VolumeStatsRule.Judge(new[] { Text("a.cs", shared) }, NoExemptions, new List<string>()));
            Assert.Contains("PER-FILE VOLUME READ", Assert.Single(VolumeStatsRule.Judge(new[] { Text("a.cs", shared + " " + perFile) }, NoExemptions, new List<string>())));

            // The old wave 4 form (its own ROW_NUMBER over its own folder expression) is not the shared text.
            const string ownDedup = "WITH reps AS (SELECT database_id, file_id, ROW_NUMBER() OVER (PARTITION BY LEFT(physical_name, 3) ORDER BY database_id, file_id) AS rn FROM sys.master_files) "
                                  + "SELECT v.volume_mount_point FROM reps f CROSS APPLY sys.dm_os_volume_stats(f.database_id, f.file_id) v WHERE f.rn = 1;";
            Assert.Contains("PER-FILE VOLUME READ", Assert.Single(VolumeStatsRule.Judge(new[] { Text("a.cs", ownDedup) }, NoExemptions, new List<string>())));

            // A message that names the function is not a call; an exemption needs its fragment; a stale one is named.
            Assert.Empty(VolumeStatsRule.Judge(new[] { Text("a.cs", "RAISERROR (N'Error reading sys.dm_os_volume_stats (expected on Azure SQL DB)', 0, 1);") }, NoExemptions, new List<string>()));
            var exempt = new[] { new VolumeStatsRule.Exemption("a.cs", "AS v;", "control") };
            Assert.Empty(VolumeStatsRule.Judge(new[] { Text("a.cs", perFile) }, exempt, new List<string>()));
            Assert.Single(VolumeStatsRule.Judge(new[] { Text("b.cs", perFile) }, exempt, new List<string>()));
            Assert.Contains("STALE EXEMPTION", Assert.Single(VolumeStatsRule.StaleExemptions(new[] { Text("b.cs", perFile) }, exempt, _ => true)));
        }

        /// <summary>The shared texts are built from each other, and each makes exactly one call.</summary>
        [Fact]
        public void The_shared_texts_hold_the_folder_key_the_online_rule_and_one_call_each()
        {
            var dirKey = SharedVolumeSql.DirKeyExpr;
            var masterFiles = SharedVolumeSql.FolderRepresentativesCte;
            var cursor = SharedVolumeSql.CursorFolderVolumesCte;

            Assert.Contains(SharedVolumeSql.FolderWithSeparatorOf("mf.physical_name"), dirKey, StringComparison.Ordinal);
            Assert.Contains("mf.[type] IN (2, 4)", dirKey, StringComparison.Ordinal);            // FILESTREAM, FULLTEXT: own key (W4-17)
            Assert.Contains("mf.physical_name LIKE N'http%'", dirKey, StringComparison.Ordinal);  // URL files: own key

            Assert.Contains(dirKey, masterFiles, StringComparison.Ordinal);
            Assert.Contains(SharedVolumeSql.OnlineFilter, masterFiles, StringComparison.Ordinal);
            Assert.Contains("WHERE d.is_online = 1", masterFiles, StringComparison.Ordinal);      // the representative is ONLINE (W4-01, K9-R1)
            Assert.Single(VolumeStatsRule.Calls(masterFiles));

            Assert.Contains(dirKey, cursor, StringComparison.Ordinal);
            // LEFT: a file is never dropped for want of a volume row. HASH (gate A3 finding F1, ruling A3-2-R1b): fvols is built once.
            Assert.Contains("FROM fdirs AS d LEFT HASH JOIN fvols AS v ON v.dir_key = d.dir_key)", cursor, StringComparison.Ordinal);
            Assert.DoesNotContain("LEFT JOIN", cursor, StringComparison.Ordinal);
            Assert.Equal("FROM @f f LEFT HASH JOIN filevols v ON v.database_id = f.dbid AND v.file_id = f.fileid", SharedVolumeSql.CursorFolderVolumesJoin);
            Assert.Single(VolumeStatsRule.Calls(cursor));

            // Ruling K9-R1: the online rule names no sys.databases, so census I-1 / guard G1 does not apply to its readers.
            Assert.DoesNotContain("sys.databases", masterFiles, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DATABASEPROPERTYEX(DB_NAME(mf.database_id), 'Status')", SharedVolumeSql.OnlineFilter, StringComparison.Ordinal);
            Assert.Contains("mf.state = 0", SharedVolumeSql.OnlineFilter, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// K9-A, THE SHIPPED BODIES THIS LANE'S STAGE A1 CHANGED: the four space alerts, panel instance.disk_space and
    /// scripts/SQLDBA.ORG.sp_triage.sql. Same rule as the census above (<see cref="VolumeStatsRule"/>), over the Config
    /// JSON files and that script only, so it is red before the change and green after it whatever the C# readers do.
    /// It needs no product build configuration. At the lane's base disk_space_low (every 60 s) and the panel called the
    /// function once per file of sys.master_files, the three cursor alerts once per file of <c>@f</c>, and sp_triage
    /// once per file of every readable database.
    /// </summary>
    public sealed class VolumeStatsShippedBodyTests
    {
        private readonly ITestOutputHelper _out;

        public VolumeStatsShippedBodyTests(ITestOutputHelper output) => _out = output;

        private static bool InScope(string file) =>
            file.StartsWith("Config/", StringComparison.Ordinal) || file == "scripts/SQLDBA.ORG.sp_triage.sql";

        private static List<ProductSqlText> Shipped() => ProductSqlTexts.ReadShippedFiles().Where(t => InScope(t.File)).ToList();

        [Fact]
        public void Every_shipped_config_body_and_sp_triage_calls_volume_stats_once_per_folder()
        {
            var texts = Shipped();
            var seen = new List<string>();
            var problems = VolumeStatsRule.Judge(texts, VolumeStatsRule.Exempt, seen);
            problems.AddRange(VolumeStatsRule.StaleExemptions(texts, VolumeStatsRule.Exempt, InScope));
            foreach (var line in seen) _out.WriteLine("READER " + line);
            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        /// <summary>Each changed body, by name, has the form the brief gives it.</summary>
        [Theory]
        [InlineData("Config/alert-definitions.json::disk_space_low:query", "FolderRepresentativesCte")]
        [InlineData("Config/dashboard-config.json::instance/instance.disk_space:sqlServer", "FolderRepresentativesCte")]
        [InlineData("Config/alert-definitions.json::log_space_full:query", "CursorFolderVolumesCte")]
        [InlineData("Config/alert-definitions.json::database_space_full:query", "CursorFolderVolumesCte")]
        [InlineData("Config/alert-definitions.json::filegroup_space:query", "CursorFolderVolumesCte")]
        [InlineData("scripts/SQLDBA.ORG.sp_triage.sql", "script: DirKeyExpr, one call per dir_key")]
        public void A_changed_body_has_its_form(string key, string expectedForm)
        {
            var text = Shipped().SingleOrDefault(t => t.Key == key);
            Assert.True(text != null, $"liveness: {key} was not found among the shipped texts");
            Assert.True(VolumeStatsRule.IsReader(text!), $"{key} no longer calls sys.dm_os_volume_stats");
            Assert.Equal(expectedForm,
                VolumeStatsRule.FormOf(text!.Sql, SharedVolumeSql.FolderRepresentativesCte, SharedVolumeSql.CursorFolderVolumesCte, SharedVolumeSql.DirKeyExpr));
        }

        /// <summary>Form F keeps the file with a NULL volume: the cursor alerts join the per-file result back with the
        /// shared final join (VolumeStatsSql.CursorFolderVolumesJoin, a LEFT HASH JOIN: gate A3 finding F1, ruling
        /// A3-2-R1b) and still read their file list from sys.database_files (they gain no sys.master_files read).</summary>
        [Theory]
        [InlineData("log_space_full")]
        [InlineData("database_space_full")]
        [InlineData("filegroup_space")]
        public void A_cursor_alert_joins_the_folder_volumes_back_per_file(string alertId)
        {
            var sql = Shipped().Single(t => t.Key == $"Config/alert-definitions.json::{alertId}:query").Sql;
            Assert.Contains(SharedVolumeSql.CursorFolderVolumesJoin, sql, StringComparison.Ordinal);
            Assert.DoesNotContain("LEFT JOIN", sql, StringComparison.Ordinal);   // neither join of Form F is a plain join
            Assert.Contains("pn NVARCHAR(260)", sql, StringComparison.Ordinal);
            Assert.Contains("FROM sys.database_files", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("sys.master_files", sql, StringComparison.OrdinalIgnoreCase);
        }
    }
}
