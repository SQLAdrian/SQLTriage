/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-3 (lane sweep2-class1-1, 2026-09-24): the setup doc docs/min-privilege-sql-login.md asks for
    /// every permission on <see cref="MonitoringLoginPermissions.All"/>, and no longer recommends
    /// db_backupoperator (critic H7: it lets a login take backups and does not give the backupset read).
    /// The reverse direction (lane min-privilege-sheet-followup, fix round 1, gate finding G6): every GRANT in the
    /// doc's T-SQL block names a server permission on the list, or one on <see cref="GrantedButNotOnTheList"/>.
    ///
    /// <para>⚠ THIS IS A TRIPWIRE, NOT THE GUARANTEE. It reads the CHARACTERS of a Markdown file: a server-level
    /// entry must appear as a <c>GRANT &lt;name&gt; TO</c> statement, and the per-database entry as a
    /// <c>CREATE USER ... FOR LOGIN</c> statement. It cannot tell a statement inside the T-SQL block from the
    /// same words in prose, and it cannot run the script. The guarantee is that the Test Connection report and
    /// the About FAQ are driven from the list itself (<see cref="PermissionReportText"/>, Pages/About.razor);
    /// this census only keeps the Markdown from falling behind it unnoticed.</para>
    ///
    /// <para>Lane min-priv-optional-grants (2026-09-28, critic C10) widened it for <see cref="MonitoringLoginPermissions.Optional"/>:
    /// the fence under <see cref="OptionalHeading"/> is checked both ways against that list, and the first fence must hold no
    /// optional grant. Same TRIPWIRE label; the structural guarantee for the optional list is OptionalMonitoringGrantsTests.</para>
    /// </summary>
    public sealed class MinPrivilegeDocCensusTests
    {
        private readonly ITestOutputHelper _out;
        public MinPrivilegeDocCensusTests(ITestOutputHelper output) => _out = output;

        private static string Doc() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "docs", "min-privilege-sql-login.md"));

        /// <summary>Why the doc falls short of the list, one line per gap. Pure, so the controls can feed it text.</summary>
        internal static List<string> Gaps(string doc)
        {
            var gaps = new List<string>();
            foreach (var p in MonitoringLoginPermissions.All)
            {
                var pattern = p.Scope == MonitoringPermissionScope.Server
                    ? @"\bGRANT\s+" + string.Join(@"\s+", p.Name.Split(' ').Select(Regex.Escape)) + @"\s+TO\b"
                    : @"\bCREATE\s+USER\s+\[?\w+\]?\s+FOR\s+LOGIN\b";
                if (!Regex.IsMatch(doc, pattern, RegexOptions.IgnoreCase))
                    gaps.Add($"docs/min-privilege-sql-login.md does not ask for {p.Name} (looked for /{pattern}/). "
                             + $"Without it: {p.WithoutIt} CHECK: the doc's T-SQL block against MonitoringLoginPermissions.All.");
            }
            if (Regex.IsMatch(doc, @"ALTER\s+ROLE\s+\[?db_backupoperator\]?\s+ADD\s+MEMBER", RegexOptions.IgnoreCase))
                gaps.Add("docs/min-privilege-sql-login.md still adds the login to db_backupoperator. It lets a login take backups and does not give "
                         + "the msdb.dbo.backupset read backup history uses; public's SELECT does (critic H7, PROVED on .\\OLD2017 and .\\NEW2022).");
            return gaps;
        }

        [Fact]
        public void The_setup_doc_asks_for_every_permission_on_the_list()
        {
            var gaps = Gaps(Doc());
            _out.WriteLine($"permissions on the list: {MonitoringLoginPermissions.All.Count}; gaps: {gaps.Count}");
            foreach (var g in gaps) _out.WriteLine("GAP " + g);
            Assert.NotEmpty(MonitoringLoginPermissions.All);
            Assert.True(gaps.Count == 0, string.Join(Environment.NewLine, gaps));
        }

        /// <summary>
        /// Server permissions the doc's T-SQL block may grant although they are not on
        /// <see cref="MonitoringLoginPermissions.All"/>, each with the reason it is not there.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> GrantedButNotOnTheList =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["CONNECT SQL"] = "Left off the list by design: a login that has an open connection holds it, so a check of it can "
                                  + "never fail (Data/Services/MonitoringLoginPermissions.cs, header, DELIBERATELY NOT ON THE LIST; critic L3).",
            };

        /// <summary>The body of the doc's first <c>```sql</c> fence, or null when there is none.</summary>
        internal static string? SqlBlock(string doc)
        {
            var m = Regex.Match(doc, @"^```sql[ \t]*\r?\n(?<body>.*?)^```", RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups["body"].Value : null;
        }

        /// <summary>The permission each <c>GRANT ... TO</c> in a T-SQL text names: comments removed, whitespace collapsed, upper case.</summary>
        internal static List<string> Grants(string sql)
        {
            var code = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            code = Regex.Replace(code, @"--[^\r\n]*", "");
            return Regex.Matches(code, @"\bGRANT\s+(?<perm>[^;\r\n]+?)\s+TO\b", RegexOptions.IgnoreCase)
                .Select(m => Regex.Replace(m.Groups["perm"].Value.Trim(), @"\s+", " ").ToUpperInvariant())
                .ToList();
        }

        /// <summary>Why a GRANT in the doc's T-SQL block is on neither list, one line per grant. Pure, so the controls can feed it text.</summary>
        internal static List<string> ReverseGaps(string doc)
        {
            var block = SqlBlock(doc);
            if (block == null)
                return new List<string> { "docs/min-privilege-sql-login.md has no ```sql block, so its grants could not be read." };
            var grants = Grants(block);
            if (grants.Count == 0)
                return new List<string> { "docs/min-privilege-sql-login.md's T-SQL block has no GRANT ... TO statement, so this census would check nothing." };
            var listed = MonitoringLoginPermissions.All.Where(p => p.Scope == MonitoringPermissionScope.Server).Select(p => p.Name).ToList();
            return grants
                .Where(g => !listed.Contains(g, StringComparer.OrdinalIgnoreCase) && !GrantedButNotOnTheList.ContainsKey(g))
                .Select(g => $"docs/min-privilege-sql-login.md's T-SQL block grants {g}, which is not on MonitoringLoginPermissions.All "
                             + "and not on GrantedButNotOnTheList. CHECK: remove the grant, or add the permission to the list with its "
                             + "WithoutIt sentence and its cites in MonitoringLoginPermissionCites.ByPermission (test project), "
                             + "or name it in GrantedButNotOnTheList with its reason.")
                .ToList();
        }

        /// <summary>
        /// The reverse of <see cref="The_setup_doc_asks_for_every_permission_on_the_list"/>: the doc grants nothing the
        /// list does not account for. ⚠ A TRIPWIRE, NOT THE GUARANTEE, like the rest of this class: it scans the
        /// CHARACTERS of the fenced block and does not parse T-SQL, so a grant written in a shape it does not recognise
        /// (one statement split over lines, or dynamic SQL) passes it. Two more blind spots, proved by the lane's
        /// second gate: role membership is not a GRANT, so an <c>ALTER SERVER ROLE ... ADD MEMBER</c> or
        /// <c>sp_addsrvrolemember</c> line (the commented sysadmin line, uncommented) passes it; and only the FIRST
        /// sql fence is read, so a grant in a later fence passes it.
        /// </summary>
        [Fact]
        public void Every_grant_in_the_setup_doc_is_on_the_list_or_named_with_a_reason()
        {
            var doc = Doc();
            _out.WriteLine("grants in the T-SQL block: " + string.Join(", ", Grants(SqlBlock(doc) ?? "")));
            var gaps = ReverseGaps(doc);
            foreach (var g in gaps) _out.WriteLine("GAP " + g);
            Assert.True(gaps.Count == 0, string.Join(Environment.NewLine, gaps));
        }

        [Fact]
        public void Control_a_grant_on_neither_list_is_a_gap()
        {
            var doc = Regex.Replace(Doc(), @"(GRANT\s+CONNECT\s+SQL\s+TO[^\r\n]*)", "$1\r\nGRANT CONTROL SERVER TO [sqltriage_monitor];", RegexOptions.IgnoreCase);
            Assert.Contains("CONTROL SERVER", Assert.Single(ReverseGaps(doc)));
        }

        [Fact]
        public void Control_a_grant_in_a_comment_or_outside_the_block_is_not_read()
        {
            var doc = Doc().Replace("```sql", "```sql\r\n-- GRANT CONTROL SERVER TO [sqltriage_monitor];")
                      + "\r\nGRANT CONTROL SERVER TO [sqltriage_monitor];\r\n";
            Assert.Empty(ReverseGaps(doc));
        }

        [Fact]
        public void Every_name_on_GrantedButNotOnTheList_is_really_off_the_list()
        {
            Assert.NotEmpty(GrantedButNotOnTheList);
            foreach (var name in GrantedButNotOnTheList.Keys)
                Assert.DoesNotContain(MonitoringLoginPermissions.All, p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Control_a_doc_without_the_view_any_database_grant_is_a_gap()
        {
            var doc = Regex.Replace(Doc(), @"GRANT\s+VIEW\s+ANY\s+DATABASE\s+TO[^\r\n]*", "", RegexOptions.IgnoreCase);
            Assert.Contains("VIEW ANY DATABASE", Assert.Single(Gaps(doc)));
        }

        [Fact]
        public void Control_a_doc_without_a_per_database_user_is_a_gap()
        {
            var doc = Regex.Replace(Doc(), @"CREATE\s+USER[^\r\n]*", "", RegexOptions.IgnoreCase);
            Assert.Contains(MonitoringLoginPermissions.UserInEachDatabase, Assert.Single(Gaps(doc)));
        }

        [Fact]
        public void Control_recommending_db_backupoperator_again_is_a_gap()
        {
            var doc = Doc() + "\nUSE msdb;\nALTER ROLE [db_backupoperator] ADD MEMBER [sqltriage_monitor];\n";
            Assert.Contains("db_backupoperator", Assert.Single(Gaps(doc)));
        }

        // ── The optional grants (lane min-priv-optional-grants, stage 2, critic C10) ─────────────────────────
        //
        // ⚠ TRIPWIRES, NOT THE GUARANTEE, like the rest of this class: they read the CHARACTERS of the Markdown and do
        // not parse T-SQL. The guarantee for the optional list is structural and lives in OptionalMonitoringGrantsTests
        // (the probe SQL's parse tree, and the real report renderer). These only keep the doc's optional script from
        // falling behind MonitoringLoginPermissions.Optional unnoticed.

        /// <summary>The heading the optional grants' T-SQL fence sits under.</summary>
        internal const string OptionalHeading = "## Optional grants SQLTriage can use";

        /// <summary>The body of the first <c>```sql</c> fence in the section under <see cref="OptionalHeading"/> (up to the
        /// next <c>## </c> heading), or null when there is none.</summary>
        internal static string? OptionalSqlBlock(string doc)
        {
            var h = Regex.Match(doc, "^" + Regex.Escape(OptionalHeading) + @"[ \t]*\r?$", RegexOptions.Multiline);
            if (!h.Success) return null;
            var rest = doc.Substring(h.Index + h.Length);
            var next = Regex.Match(rest, @"^## ", RegexOptions.Multiline);
            return SqlBlock(next.Success ? rest.Substring(0, next.Index) : rest);
        }

        /// <summary>Each <c>GRANT SELECT|EXECUTE ON &lt;object&gt; TO</c> in a T-SQL text, comments removed, as (permission,
        /// three-part object name). A two-part name is qualified with the database of the last <c>USE</c> before it.</summary>
        internal static List<(string Permission, string Object)> ObjectGrants(string sql)
        {
            var code = Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            code = Regex.Replace(code, @"--[^\r\n]*", "");
            var grants = new List<(string, string)>();
            string? db = null;
            foreach (Match m in Regex.Matches(code,
                         @"\bUSE\s+\[?(?<db>\w+)\]?|\bGRANT\s+(?<perm>SELECT|EXECUTE)\s+ON\s+(?:OBJECT::)?(?<obj>[\w\.\[\]]+)\s+TO\b",
                         RegexOptions.IgnoreCase))
            {
                if (m.Groups["db"].Success) { db = m.Groups["db"].Value; continue; }
                var obj = m.Groups["obj"].Value.Replace("[", "").Replace("]", "");
                if (obj.Split('.').Length == 2 && db != null) obj = db + "." + obj;
                grants.Add((m.Groups["perm"].Value.ToUpperInvariant(), obj));
            }
            return grants;
        }

        private static bool OnARow(string permission, string obj) =>
            MonitoringLoginPermissions.Optional.SelectMany(g => g.Objects).Any(o =>
                string.Equals(o.Permission, permission, StringComparison.OrdinalIgnoreCase)
                && string.Equals(o.Object, obj, StringComparison.OrdinalIgnoreCase));

        /// <summary>Forward: every object on every optional row has a GRANT in the optional fence. Pure, so the
        /// controls can feed it text. ⚠ TRIPWIRE: it reads characters.</summary>
        internal static List<string> OptionalGaps(string doc)
        {
            var block = OptionalSqlBlock(doc);
            if (block == null)
                return new List<string> { $"docs/min-privilege-sql-login.md has no ```sql fence under \"{OptionalHeading}\"." };
            var grants = ObjectGrants(block);
            var gaps = new List<string>();
            foreach (var g in MonitoringLoginPermissions.Optional)
                foreach (var o in g.Objects)
                    if (!grants.Any(x => string.Equals(x.Permission, o.Permission, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(x.Object, o.Object, StringComparison.OrdinalIgnoreCase)))
                        gaps.Add($"the optional fence does not GRANT {o.Permission} ON {o.Object} ({g.Name}). "
                                 + "CHECK: the doc's optional fence against MonitoringLoginPermissions.Optional.");
            return gaps;
        }

        /// <summary>Reverse: every GRANT in the optional fence names an object and permission of some optional row.
        /// ⚠ TRIPWIRE: it reads characters, so a grant in a shape the patterns do not recognise passes it.</summary>
        internal static List<string> OptionalReverseGaps(string doc)
        {
            var block = OptionalSqlBlock(doc);
            if (block == null)
                return new List<string> { $"docs/min-privilege-sql-login.md has no ```sql fence under \"{OptionalHeading}\"." };
            var gaps = new List<string>();
            var objectGrants = ObjectGrants(block);
            var allGrants = Grants(block);
            if (allGrants.Count != objectGrants.Count)
                gaps.Add($"the optional fence has {allGrants.Count} GRANT ... TO statements and only {objectGrants.Count} are "
                         + $"GRANT SELECT|EXECUTE ON <object>: {string.Join(", ", allGrants)}. Only the optional rows' object grants belong there.");
            foreach (var (perm, obj) in objectGrants)
                if (!OnARow(perm, obj))
                    gaps.Add($"the optional fence grants {perm} ON {obj}, which no row of MonitoringLoginPermissions.Optional lists.");
            return gaps;
        }

        /// <summary>Critic C10: the optional fence grants every object on the optional list. ⚠ TRIPWIRE (reads characters).</summary>
        [Fact]
        public void The_optional_sql_fence_grants_every_object_on_the_optional_list()
        {
            var doc = Doc();
            _out.WriteLine("object grants in the optional fence: " + string.Join(", ", ObjectGrants(OptionalSqlBlock(doc) ?? "").Select(g => $"{g.Permission} {g.Object}")));
            var gaps = OptionalGaps(doc);
            Assert.True(gaps.Count == 0, string.Join(Environment.NewLine, gaps));
        }

        /// <summary>Critic C10, the reverse: every GRANT in the optional fence is an object of an optional row. ⚠ TRIPWIRE
        /// (reads characters).</summary>
        [Fact]
        public void Every_grant_in_the_optional_sql_fence_is_on_the_optional_list()
        {
            var gaps = OptionalReverseGaps(Doc());
            Assert.True(gaps.Count == 0, string.Join(Environment.NewLine, gaps));
        }

        /// <summary>Critic C10: the optional script goes in its OWN fence, never in the first one (the minimum set a
        /// reader copies whole). Mutation M4 puts an optional GRANT in the first fence. ⚠ TRIPWIRE (reads characters).</summary>
        [Fact]
        public void No_optional_grant_is_in_the_first_sql_fence()
        {
            var first = SqlBlock(Doc());
            Assert.NotNull(first);
            var optional = ObjectGrants(first!).Where(g => OnARow(g.Permission, g.Object)).ToList();
            Assert.True(optional.Count == 0, "the first ```sql fence grants optional objects: "
                + string.Join(", ", optional.Select(g => $"{g.Permission} ON {g.Object}")));
        }

        /// <summary>The optional fence also creates a user in msdb, and <see cref="Gaps"/> looks for CREATE USER anywhere in
        /// the doc, so it would no longer notice the FIRST fence losing its per-database user. This pins that user in the
        /// first fence itself. ⚠ TRIPWIRE (reads characters).</summary>
        [Fact]
        public void The_first_sql_fence_still_creates_the_per_database_user()
        {
            var first = SqlBlock(Doc());
            Assert.NotNull(first);
            Assert.Matches(new Regex(@"\bCREATE\s+USER\s+\[?\w+\]?\s+FOR\s+LOGIN\b", RegexOptions.IgnoreCase), first!);
        }

        [Fact]
        public void Control_an_optional_fence_without_sysproxylogin_is_a_gap()
        {
            var doc = Regex.Replace(Doc(), @"GRANT\s+SELECT\s+ON\s+\S*sysproxylogin\S*\s+TO[^\r\n]*", "", RegexOptions.IgnoreCase);
            Assert.Contains("msdb.dbo.sysproxylogin", Assert.Single(OptionalGaps(doc)));
        }

        [Fact]
        public void Control_an_optional_fence_granting_an_unlisted_object_is_a_gap()
        {
            var block = OptionalSqlBlock(Doc());
            Assert.NotNull(block);
            var doc = Doc().Replace(block!, block + "GRANT SELECT ON dbo.sysmail_mailitems TO [sqltriage_monitor];\r\n");
            Assert.Contains("sysmail_mailitems", Assert.Single(OptionalReverseGaps(doc)));
        }

        [Fact]
        public void Control_a_server_grant_in_the_optional_fence_is_a_gap()
        {
            var block = OptionalSqlBlock(Doc());
            Assert.NotNull(block);
            var doc = Doc().Replace(block!, block + "GRANT ALTER TRACE TO [sqltriage_monitor];\r\n");
            Assert.Contains("ALTER TRACE", Assert.Single(OptionalReverseGaps(doc)));
        }

        /// <summary>The first paragraph under <see cref="OptionalHeading"/> (the optional grants' intro, which carries their
        /// version sentence), or null when the heading or the paragraph is missing.</summary>
        internal static string? OptionalIntro(string doc)
        {
            var h = Regex.Match(doc, "^" + Regex.Escape(OptionalHeading) + @"[ \t]*\r?$", RegexOptions.Multiline);
            if (!h.Success) return null;
            var p = Regex.Match(doc.Substring(h.Index + h.Length), @"\A(?:[ \t]*\r?\n)*(?<para>[^\r\n]+(?:\r?\n[^\r\n]+)*)");
            return p.Success ? p.Groups["para"].Value : null;
        }

        /// <summary>Lane min-priv-optional-grants-2017-2022 stage B (B-INV-2): the page's optional-grants intro states each
        /// optional grant's version sentence (<see cref="OptionalMonitoringGrant.Measured"/>, which the About page renders;
        /// Test Connection does not show it) verbatim, so the page and the app cannot drift apart. ⚠ TRIPWIRE, NOT A GUARANTEE: it reads the CHARACTERS
        /// of the Markdown (a reworded or re-wrapped intro turns it red even when the facts agree). The version facts
        /// themselves are pinned in OptionalMonitoringGrantsTests.The_optional_list_is_the_ruled_list_and_well_formed.</summary>
        [Fact]
        public void The_optional_grants_intro_states_each_optional_grants_measured_sentence()
        {
            var intro = OptionalIntro(Doc());
            Assert.NotNull(intro);
            _out.WriteLine("optional-grants intro: " + intro);
            foreach (var g in MonitoringLoginPermissions.Optional)
                Assert.True(intro!.Contains(g.Measured, StringComparison.Ordinal),
                    $"the paragraph under \"{OptionalHeading}\" does not contain {g.Name}'s Measured sentence verbatim: \"{g.Measured}\". "
                    + "CHECK: docs/min-privilege-sql-login.md's optional-grants intro against MonitoringLoginPermissions.Optional.");
        }
    }
}
