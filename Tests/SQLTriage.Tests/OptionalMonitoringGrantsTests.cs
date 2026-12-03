/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane min-priv-optional-grants, stage 2 (2026-09-28). The optional grants live in ONE list,
    /// <see cref="MonitoringLoginPermissions.Optional"/> (S2-INV-1), and never in <see cref="MonitoringLoginPermissions.All"/>
    /// (S2-INV-4). These tests hold that list to the code:
    /// <list type="bullet">
    /// <item>the Test Connection probe reads every object on it, and nothing else in msdb, with one guarded
    /// HAS_PERMS_BY_NAME per object: a STRUCTURAL census over the probe SQL's parse tree (critic C1, C8);</item>
    /// <item>"held" means every object bit reads exactly 1, and NULL is not held (critic C4);</item>
    /// <item>the report renders one line per row not held, none per row held, and never changes the required verdict
    /// (critic C6, S2-INV-4): a STRUCTURAL census that iterates the list and calls the real renderer;</item>
    /// <item>the probe SQL passes <see cref="SqlSafetyValidator"/> (critic C7).</item>
    /// </list>
    /// The Markdown setup doc's optional fence is checked by MinPrivilegeDocCensusTests, which is a TRIPWIRE.
    /// </summary>
    public sealed class OptionalMonitoringGrantsTests
    {
        private readonly ITestOutputHelper _out;
        public OptionalMonitoringGrantsTests(ITestOutputHelper output) => _out = output;

        private const string Server = "MSI\\AG2";

        private static IEnumerable<OptionalGrantObject> AllObjects() =>
            MonitoringLoginPermissions.Optional.SelectMany(g => g.Objects);

        private static Dictionary<string, int?> Bits(int? value) =>
            AllObjects().ToDictionary(o => o.Column, _ => value, StringComparer.Ordinal);

        /// <summary>A non-sysadmin, on-premises result with every REQUIRED permission held.</summary>
        private static MonitoringPermissionProbeResult Result(
            IReadOnlyDictionary<string, int?>? bits, bool sysadmin = false, int engine = 3, int? vad = 1) =>
            new(sysadmin, engine, 17, 1, 1, 1, vad, 1, 5, 0, bits, AlterTrace: 1);

        private IReadOnlyList<string> Lines(MonitoringPermissionProbeResult r)
        {
            var lines = PermissionReportText.Lines(Server, r);
            foreach (var l in lines) _out.WriteLine(l);
            return lines;
        }

        private static string OptionalLine(OptionalMonitoringGrant g) =>
            $"{Server}: optional, not held: {g.Name}. Without it, SQLTriage cannot fully assess {g.NotAssessed}.";

        private const string NothingMissing = "no monitoring permission SQLTriage checks is missing";

        // ── The list ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The list as ruled on 2026-09-28: two rows, 13 and 3 objects, and the four objects the stage 1
        /// harness did not bit-probe are marked so (critic C1).</summary>
        [Fact]
        public void The_optional_list_is_the_ruled_list_and_well_formed()
        {
            var rows = MonitoringLoginPermissions.Optional;
            Assert.Equal(
                new[] { MonitoringLoginPermissions.OptionalSqlAgentRead, MonitoringLoginPermissions.OptionalDatabaseMailRead },
                rows.Select(g => g.Name));
            Assert.Equal(13, rows[0].Objects.Count);
            Assert.Equal(3, rows[1].Objects.Count);
            Assert.Equal(
                new[] { "msdb.dbo.sysjobschedules", "msdb.dbo.sysmail_profileaccount", "msdb.dbo.sysnotifications", "msdb.dbo.sysproxylogin" },
                AllObjects().Where(o => !o.BitMeasuredAgainstRead).Select(o => o.Object).OrderBy(x => x, StringComparer.Ordinal));

            var columns = AllObjects().Select(o => o.Column).ToList();
            Assert.Equal(columns.Count, columns.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var o in AllObjects())
            {
                Assert.StartsWith("msdb.dbo.", o.Object);
                Assert.Contains(o.Permission, new[] { "SELECT", "EXECUTE" });
            }
            foreach (var g in rows)
            {
                foreach (var text in new[] { g.Name, g.NotAssessed, g.AlsoAllows, g.Measured })
                {
                    Assert.False(string.IsNullOrWhiteSpace(text), g.Name);
                    Assert.DoesNotContain("—", text);   // voice guide: no em-dashes in new copy
                }
                Assert.False(g.NotAssessed.EndsWith(".", StringComparison.Ordinal), "NotAssessed is a noun phrase inside a sentence");
                Assert.EndsWith(".", g.AlsoAllows);
                // S2-INV-5 / stage B (B-INV-2): every grant sentence carries its version scope, all three measured versions
                // with their builds, and no "not yet" left over from before the 2017 and 2022 windows.
                Assert.Contains("SQL Server 2017 (14.0.2130.4)", g.Measured);
                Assert.Contains("SQL Server 2022 (16.0.4275.2)", g.Measured);
                Assert.Contains("SQL Server 2025 (17.0.1135.8)", g.Measured);
                Assert.DoesNotContain("not yet", g.Measured, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>INV-8 / S2-INV-4: an optional grant is never a required one. Mutation M5 adds one to All.</summary>
        [Fact]
        public void No_optional_row_is_on_the_required_list()
        {
            foreach (var g in MonitoringLoginPermissions.Optional)
                Assert.DoesNotContain(MonitoringLoginPermissions.All, p => string.Equals(p.Name, g.Name, StringComparison.OrdinalIgnoreCase));
        }

        // ── The probe SQL (STRUCTURAL: read from the parse tree) ─────────────────────────────────────────

        private sealed record ObjectCall(string Alias, string Object, string ObjectType, string Permission, bool Guarded);

        /// <summary>Every HAS_PERMS_BY_NAME call in the probe whose first argument is a string (an object call), with
        /// the alias of the select column it sits in, and whether that column is exactly the Azure guard
        /// <c>CASE WHEN CONVERT(int, SERVERPROPERTY('EngineEdition')) = 5 THEN NULL ELSE HAS_PERMS_BY_NAME(...) END</c>.</summary>
        private static List<ObjectCall> ObjectCalls()
        {
            var script = new TSql160Parser(true).Parse(new StringReader(MonitoringPermissionProbe.Sql), out var errors) as TSqlScript;
            Assert.True(script != null && errors.Count == 0, "the probe SQL does not parse: " + string.Join("; ", errors.Select(e => e.Message)));
            var select = Assert.IsType<SelectStatement>(Assert.Single(Assert.Single(script!.Batches).Statements));
            var spec = Assert.IsType<QuerySpecification>(select.QueryExpression);

            var calls = new List<ObjectCall>();
            foreach (var element in spec.SelectElements)
            {
                if (element is not SelectScalarExpression column) continue;
                var found = new List<FunctionCall>();
                column.Expression.Accept(new HasPermsCollector(found));
                foreach (var f in found)
                {
                    if (f.Parameters.Count < 3 || f.Parameters[0] is not StringLiteral obj) continue;   // server-scope calls pass NULL first
                    calls.Add(new ObjectCall(
                        column.ColumnName?.Value ?? "",
                        obj.Value,
                        (f.Parameters[1] as StringLiteral)?.Value ?? "",
                        (f.Parameters[2] as StringLiteral)?.Value ?? "",
                        IsAzureGuard(column.Expression, f)));
                }
            }
            return calls;
        }

        private static bool IsAzureGuard(ScalarExpression e, FunctionCall call)
        {
            if (e is not SearchedCaseExpression c || c.WhenClauses.Count != 1 || !ReferenceEquals(c.ElseExpression, call)) return false;
            var when = c.WhenClauses[0];
            if (when.ThenExpression is not NullLiteral) return false;
            if (when.WhenExpression is not BooleanComparisonExpression cmp || cmp.ComparisonType != BooleanComparisonType.Equals) return false;
            if (cmp.SecondExpression is not IntegerLiteral five || five.Value != "5") return false;
            var fn = cmp.FirstExpression is ConvertCall cv ? cv.Parameter as FunctionCall : cmp.FirstExpression as FunctionCall;
            return fn != null
                && string.Equals(fn.FunctionName?.Value, "SERVERPROPERTY", StringComparison.OrdinalIgnoreCase)
                && fn.Parameters.Count == 1 && fn.Parameters[0] is StringLiteral prop
                && string.Equals(prop.Value, "EngineEdition", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class HasPermsCollector : TSqlFragmentVisitor
        {
            private readonly List<FunctionCall> _calls;
            public HasPermsCollector(List<FunctionCall> calls) => _calls = calls;
            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "HAS_PERMS_BY_NAME", StringComparison.OrdinalIgnoreCase))
                    _calls.Add(node);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>
        /// Critic C1, the structural census: for EVERY object on EVERY optional row, the probe has a HAS_PERMS_BY_NAME
        /// call with that exact object and permission, in a column aliased <see cref="OptionalGrantObject.Column"/> (the
        /// name ProbeAsync reads it by). And the reverse: every object call in the probe belongs to a row. Mutation M1
        /// removes msdb.dbo.sysproxylogin's column.
        /// </summary>
        [Fact]
        public void The_probe_reads_every_optional_object_and_nothing_else()
        {
            var calls = ObjectCalls();
            foreach (var c in calls) _out.WriteLine($"{c.Alias}: HAS_PERMS_BY_NAME('{c.Object}', '{c.ObjectType}', '{c.Permission}') guarded={c.Guarded}");

            var failures = new List<string>();
            foreach (var g in MonitoringLoginPermissions.Optional)
                foreach (var o in g.Objects)
                    if (!calls.Any(c => c.Object == o.Object && c.Permission == o.Permission && c.ObjectType == "OBJECT" && c.Alias == o.Column))
                        failures.Add($"{g.Name}: the probe has no HAS_PERMS_BY_NAME('{o.Object}', 'OBJECT', '{o.Permission}') AS {o.Column}");
            foreach (var c in calls)
                if (!AllObjects().Any(o => o.Object == c.Object && o.Permission == c.Permission && o.Column == c.Alias))
                    failures.Add($"the probe reads HAS_PERMS_BY_NAME('{c.Object}', '{c.ObjectType}', '{c.Permission}') AS {c.Alias}, which no optional row lists");
            Assert.Equal(calls.Count, calls.Select(c => c.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures)
                + Environment.NewLine + "CHECK: MonitoringPermissionProbe.Sql against MonitoringLoginPermissions.Optional.");
        }

        /// <summary>Critic C8: every optional bit is guarded so it is never evaluated on Azure SQL Database.</summary>
        [Fact]
        public void Every_optional_bit_is_guarded_off_on_Azure_SQL_Database()
        {
            var calls = ObjectCalls();
            Assert.Equal(AllObjects().Count(), calls.Count);
            Assert.All(calls, c => Assert.True(c.Guarded, $"{c.Alias} is not wrapped in the engine-edition-5 guard"));
        }

        /// <summary>Critic C7: the probe stays read-only by the product's own validator (Data/SqlSafetyValidator.cs).</summary>
        [Fact]
        public void The_probe_sql_passes_the_safety_validator()
        {
            var result = SqlSafetyValidator.Validate(MonitoringPermissionProbe.Sql);
            Assert.True(result.IsSafe, $"{result.Reason} ({result.MatchedPattern})");
        }

        // ── Held / not held (pure) ────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Critic C4: an optional object bit is held ONLY when it reads exactly 1. For every object on every row: NULL,
        /// 0 or a missing key makes that row not held, and the report names it. Also a result with no optional reading.
        /// Mutation M2 treats NULL as held.
        /// </summary>
        [Fact]
        public void A_null_or_missing_optional_bit_is_not_held()
        {
            foreach (var g in MonitoringLoginPermissions.Optional)
            {
                foreach (var o in g.Objects)
                {
                    foreach (var variant in new[] { "NULL", "0", "missing" })
                    {
                        var bits = Bits(1);
                        if (variant == "missing") bits.Remove(o.Column);
                        else bits[o.Column] = variant == "NULL" ? (int?)null : 0;
                        var r = Result(bits);
                        Assert.False(PermissionReportText.IsHeld(g, r), $"{g.Name}: {o.Column} = {variant} read as held");
                        var lines = PermissionReportText.Lines(Server, r);
                        Assert.Equal(new[] { OptionalLine(g) }, lines.Where(l => l.Contains("optional, not held", StringComparison.Ordinal)));
                    }
                }
            }
            Assert.All(MonitoringLoginPermissions.Optional, g => Assert.False(PermissionReportText.IsHeld(g, Result(null))));
        }

        /// <summary>
        /// INV-6 (1), STRUCTURAL: iterate the list and call the real renderer. A non-sysadmin, on-premises result with
        /// every optional row not held renders exactly one line per row, in list order, after the required verdict.
        /// </summary>
        [Fact]
        public void Every_optional_row_not_held_is_rendered_once()
        {
            var lines = Lines(Result(Bits(0)));
            var optional = lines.Where(l => l.Contains("optional, not held", StringComparison.Ordinal)).ToList();
            Assert.Equal(MonitoringLoginPermissions.Optional.Select(OptionalLine), optional);
            foreach (var g in MonitoringLoginPermissions.Optional)
            {
                var one = Bits(1);
                foreach (var o in g.Objects) one[o.Column] = 0;
                Assert.Equal(new[] { OptionalLine(g) }, Lines(Result(one)).Where(l => l.Contains("optional, not held", StringComparison.Ordinal)));
            }
        }

        /// <summary>Critic C6: a held optional row adds no line. Mutation M3 emits a line for a held row.</summary>
        [Fact]
        public void A_held_optional_row_adds_no_line()
        {
            var line = Assert.Single(Lines(Result(Bits(1))));
            Assert.Contains(NothingMissing, line);
        }

        /// <summary>
        /// S2-INV-4 / INV-8 and critic C6: every required grant held and NO optional row held is still a PASS: the
        /// "nothing missing" line, then exactly one optional line per row, and no "lacks" line. Mutation M5 adds an
        /// optional row to All.
        /// </summary>
        [Fact]
        public void Every_required_held_and_no_optional_held_is_still_a_pass()
        {
            var lines = Lines(Result(Bits(0)));
            Assert.Equal(1 + MonitoringLoginPermissions.Optional.Count, lines.Count);
            Assert.Contains(NothingMissing, lines[0]);
            Assert.DoesNotContain(lines, l => l.Contains(" lacks ", StringComparison.Ordinal));
            Assert.Equal(MonitoringLoginPermissions.Optional.Select(OptionalLine), lines.Skip(1));
            Assert.Empty(PermissionReportText.Missing(Result(Bits(0))));
        }

        /// <summary>A required gap is still reported first and unchanged; the optional lines follow it.</summary>
        [Fact]
        public void A_required_gap_comes_first_and_the_optional_lines_follow()
        {
            var lines = Lines(Result(Bits(0), vad: 0));
            Assert.Equal(1 + MonitoringLoginPermissions.Optional.Count, lines.Count);
            Assert.Contains("lacks VIEW ANY DATABASE", lines[0]);
            Assert.DoesNotContain(lines, l => l.Contains(NothingMissing, StringComparison.Ordinal));
            Assert.Equal(MonitoringLoginPermissions.Optional.Select(OptionalLine), lines.Skip(1));
        }

        /// <summary>Critic C8: the sysadmin and Azure SQL Database early answers stay single lines, whatever the
        /// optional bits read (on Azure the guard makes every one NULL).</summary>
        [Fact]
        public void Sysadmin_and_Azure_stay_single_lines_whatever_the_optional_bits()
        {
            Assert.Contains("not checked on Azure SQL Database", Assert.Single(Lines(Result(Bits(null), engine: PermissionReportText.AzureSqlDatabaseEngineEdition))));
            Assert.Contains("sysadmin", Assert.Single(Lines(Result(Bits(0), sysadmin: true))));
        }

        // ── The About page FAQ (fix round 1, gate F2 / verifier V-F6) ────────────────────────────────────

        /// <summary>
        /// S2-INV-2: the About page FAQ renders every optional row from <see cref="MonitoringLoginPermissions.Optional"/>
        /// itself: an <c>@foreach</c> over that list whose body has an <c>&lt;li&gt;</c> rendering the row's name.
        /// ⚠ TRIPWIRE, NOT THE GUARANTEE: it reads the CHARACTERS of Pages/About.razor (there is no bUnit in this repo), so
        /// a loop written in a shape the pattern does not recognise fails it, and markup that renders the list some other
        /// way passes it. Mutation G1 deletes the <c>&lt;li&gt;</c>.
        /// </summary>
        [Fact]
        public void The_about_page_renders_every_optional_row_by_name()
        {
            var razor = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Pages", "About.razor"));
            var loops = Regex.Matches(razor,
                @"@foreach\s*\(\s*var\s+(?<v>\w+)\s+in\s+MonitoringLoginPermissions\.Optional\s*\)\s*\{(?<body>[^{}]*)\}");
            var loop = Assert.Single(loops);
            var v = loop.Groups["v"].Value;
            _out.WriteLine($"@foreach over MonitoringLoginPermissions.Optional, variable '{v}', body: {loop.Groups["body"].Value.Trim()}");
            Assert.Matches(new Regex(@"<li>[^\r\n]*@" + Regex.Escape(v) + @"\.Name\b[^\r\n]*</li>"), loop.Groups["body"].Value);
        }
    }
}
