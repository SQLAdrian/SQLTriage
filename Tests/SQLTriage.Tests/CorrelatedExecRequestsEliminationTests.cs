/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.QueryContext;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The rule of class K4, shared by the whole-product census and the shipped-body test below.
    ///
    /// <para><b>INVARIANT (K4, lane antigravity-waves-1-7-land; queue items
    /// live-sessions-old-page-correlated-exists-cost and alert-subject-resolver-for-the-job-history-limiter).</b>
    /// No product query runs a subquery over <c>sys.dm_exec_requests</c> once per session or request row (an
    /// EXISTS, a scalar subquery in the select list, or an APPLY whose WHERE names a column of the outer row). It
    /// reads the requests ONCE, in a derived table grouped or numbered by the join column, and joins that. The
    /// done-list allows one other answer, a measured cost: such a site holds a row on
    /// <see cref="MeasuredCost"/> that names the measurement.</para>
    ///
    /// <para><b>TRIPWIRE, stated plainly.</b> The SITES are enumerated from structure
    /// (<see cref="ProductSqlTexts"/>: Roslyn syntax trees, Razor through RazorGeneratedSources, a JSON parse, whole
    /// .sql files). Correlation is then read from the text's CHARACTERS, comments removed: a parenthesised SELECT that
    /// reads <c>sys.dm_exec_requests</c> in its own FROM, and whose own level (nested parentheses left out) names
    /// <c>alias.column</c> for an alias its own FROM, JOIN and APPLY terms do not declare. So it cannot see a
    /// correlation written with an UNQUALIFIED outer column, and it reads a schema-qualified column
    /// (<c>sys.x.y</c>) as declared. That is a tripwire, not the guarantee.</para>
    /// </summary>
    internal static class CorrelatedRequestsRule
    {
        /// <summary>Third-party text, by file: not changed, not checked.</summary>
        internal static readonly IReadOnlyDictionary<string, string> ThirdParty = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["BPScripts/01. MaintenanceSolution.sql"] =
                "third-party script (the SQL Server Maintenance Solution), kept as published: its queue tables test whether the request "
                + "that claimed a row is still running.",
        };

        /// <summary>One correlated subquery that stays, with its measured cost: a subquery in <paramref name="File"/>
        /// whose text holds <paramref name="Fragment"/>. Empty today. Keyed on the statement's own text.</summary>
        internal sealed record Measured(string File, string Fragment, string Why);

        internal static readonly IReadOnlyList<Measured> MeasuredCost = Array.Empty<Measured>();

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        private static readonly Regex StartsSelect = new(@"\G\s*SELECT\b", Options);

        private static readonly Regex ReadsRequests = new(@"\b(?:FROM|JOIN)\s+\[?sys\]?\.\[?dm_exec_requests\]?", Options);

        /// <summary>A row source at the subquery's own level and the alias it declares (group 1). Nested parentheses
        /// have been reduced to <c>()</c> before this runs.</summary>
        private static readonly Regex Source =
            new(@"\b(?:FROM|JOIN|APPLY)\s+(?:[\w.\[\]#@]+)?\s*(?:\(\))?\s*(?:WITH\s*\(\)\s*)?(?:AS\s+)?(\[?\w+\]?)?", Options);

        /// <summary><c>qualifier.column</c> (group 1 is the qualifier), not the tail of a longer name.</summary>
        private static readonly Regex Qualified = new(@"(?<![\w.'\]@#])(\[?\w+\]?)\.\[?\w+\]?", Options);

        private static readonly HashSet<string> NotAnAlias = new(StringComparer.OrdinalIgnoreCase)
        {
            "WHERE", "ON", "GROUP", "ORDER", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "JOIN", "UNION", "HAVING", "WITH", "AS",
            "SELECT", "FROM", "APPLY", "SET", "AND", "OR", "OPTION", "EXCEPT", "INTERSECT", "PIVOT", "UNPIVOT", "FOR",
        };

        /// <summary>Qualifiers that name a schema, a database or a trigger table, never an outer row.</summary>
        private static readonly HashSet<string> NotARow = new(StringComparer.OrdinalIgnoreCase)
        {
            "sys", "dbo", "msdb", "master", "tempdb", "information_schema", "N", "inserted", "deleted",
        };

        internal sealed record Finding(string Subquery, IReadOnlyList<string> OuterAliases);

        /// <summary>The parenthesised SELECTs of a text, innermost first.</summary>
        private static IEnumerable<string> Subqueries(string sql)
        {
            var open = new Stack<int>();
            for (var i = 0; i < sql.Length; i++)
            {
                if (sql[i] == '(')
                {
                    open.Push(i);
                }
                else if (sql[i] == ')' && open.Count > 0)
                {
                    var start = open.Pop();
                    if (StartsSelect.Match(sql, start + 1).Success) yield return sql.Substring(start + 1, i - start - 1);
                }
            }
        }

        /// <summary>The subquery with every nested parenthesis group reduced to <c>()</c>.</summary>
        private static string OwnLevel(string body)
        {
            var sb = new StringBuilder(body.Length);
            var depth = 0;
            foreach (var c in body)
            {
                if (c == '(')
                {
                    if (depth == 0) sb.Append("()");
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (depth == 0)
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        private static string Bare(string name) => name.Trim('[', ']');

        /// <summary>Every correlated subquery over sys.dm_exec_requests in one SQL text.</summary>
        internal static List<Finding> Correlated(string sql)
        {
            var findings = new List<Finding>();
            if (sql.IndexOf("dm_exec_requests", StringComparison.OrdinalIgnoreCase) < 0) return findings;

            foreach (var body in Subqueries(sql))
            {
                var own = OwnLevel(body);
                if (!ReadsRequests.IsMatch(own)) continue;

                var declared = new HashSet<string>(
                    Source.Matches(own).Cast<Match>().Select(m => Bare(m.Groups[1].Value)).Where(a => a.Length > 0 && !NotAnAlias.Contains(a)),
                    StringComparer.OrdinalIgnoreCase);

                var outer = Qualified.Matches(own).Cast<Match>().Select(m => Bare(m.Groups[1].Value))
                    .Where(q => !declared.Contains(q) && !NotARow.Contains(q) && !q.All(char.IsDigit))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(q => q, StringComparer.OrdinalIgnoreCase).ToList();

                if (outer.Count > 0) findings.Add(new Finding(body, outer));
            }

            return findings;
        }

        internal static List<string> Judge(IEnumerable<ProductSqlText> texts, List<string> seen)
        {
            var problems = new List<string>();
            foreach (var text in texts)
            {
                var findings = Correlated(text.Sql);
                if (findings.Count == 0) continue;

                if (ThirdParty.TryGetValue(text.File, out var why))
                {
                    seen.Add($"{text.Site}: {findings.Count} correlated subquery(ies), THIRD-PARTY: {why}");
                    continue;
                }

                foreach (var f in findings)
                {
                    var measured = MeasuredCost.FirstOrDefault(m => m.File == text.File && f.Subquery.Contains(m.Fragment, StringComparison.Ordinal));
                    if (measured != null)
                    {
                        seen.Add($"{text.Site}: MEASURED: {measured.Why}");
                        continue;
                    }

                    seen.Add($"{text.Site}: CORRELATED on {string.Join(", ", f.OuterAliases)}");
                    problems.Add($"CORRELATED READ OF sys.dm_exec_requests {text.Site}: this subquery runs once per outer row (it names "
                                 + $"{string.Join(", ", f.OuterAliases)}, which its own FROM does not declare). Read the requests once in a derived table "
                                 + "grouped or numbered by the join column and join it (as SessionDataService's blk and PainNowSampler's req do), or "
                                 + "record the measured cost in CorrelatedRequestsRule.MeasuredCost. Subquery: " + SqlScan.Clip(f.Subquery, 220));
                }
            }

            return problems;
        }
    }

    /// <summary>
    /// THE WHOLE-PRODUCT CENSUS of class K4 (the rule and its limits: <see cref="CorrelatedRequestsRule"/>), and the
    /// pins on the three forms wave 3 built. Until this lane the class held only the pins: a search for the literal
    /// text <c>EXISTS (SELECT 1 FROM sys.dm_exec_requests</c> in three places (a TRIPWIRE on characters, and labelled
    /// so now), which is how an OUTER APPLY, two scalar subqueries and the Config JSON twins stayed unseen (W3-04).
    /// </summary>
    public sealed class CorrelatedExecRequestsEliminationTests
    {
        private readonly ITestOutputHelper _out;

        public CorrelatedExecRequestsEliminationTests(ITestOutputHelper output) => _out = output;

        /// <summary>TRIPWIRE: a character search for one literal shape. The census below is the wider check.</summary>
        private static readonly Regex CorrelatedExecRequestsExists = new(
            @"EXISTS\s*\(\s*SELECT\s+1\s+FROM\s+sys\.dm_exec_requests\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>TRIPWIRE (characters): the three statements wave 3 rewrote keep their joined forms.</summary>
        [Fact]
        public void LiveSessionPainNowAndQueryContext_ContainNoCorrelatedExecRequestsExists()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var sessionService = File.ReadAllText(Path.Combine(root, "Data", "SessionDataService.cs"));

            Assert.DoesNotMatch(CorrelatedExecRequestsExists, sessionService);
            Assert.DoesNotMatch(CorrelatedExecRequestsExists, PainNowSampler.Batch);
            Assert.DoesNotMatch(CorrelatedExecRequestsExists, QueryContextSql.CurrentBlocking);

            Assert.Contains("blk.blocked_count > 0", sessionService, StringComparison.Ordinal);
            Assert.Contains("LEFT JOIN (SELECT DISTINCT r.session_id FROM sys.dm_exec_requests r) req", PainNowSampler.Batch, StringComparison.Ordinal);
            Assert.Contains("WHERE req.session_id IS NULL", PainNowSampler.Batch, StringComparison.Ordinal);
            Assert.Contains("blk ON blk.blocking_session_id = r.session_id", QueryContextSql.CurrentBlocking, StringComparison.Ordinal);
        }

        [Fact]
        public void No_product_sql_runs_a_subquery_over_dm_exec_requests_per_row()
        {
            var texts = ProductSqlTexts.ReadAll(_out, "the SQL texts the dm_exec_requests census reads (Razor pages come from a Release build only)");

            var seen = new List<string>();
            var problems = CorrelatedRequestsRule.Judge(texts, seen);
            foreach (var line in seen.OrderBy(s => s, StringComparer.Ordinal)) _out.WriteLine("SUBQUERY " + line);

            // Haystack before needle: the readers of the DMV must be found in every kind of source.
            var readers = texts.Where(t => t.Sql.IndexOf("sys.dm_exec_requests", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            _out.WriteLine($"texts that name sys.dm_exec_requests: {readers.Count}");
            foreach (var kind in new[] { ProductSqlTexts.KindCs, ProductSqlTexts.KindJson, ProductSqlTexts.KindSql })
                Assert.True(readers.Any(r => r.Kind == kind), $"liveness: no text naming sys.dm_exec_requests was found in any {kind} source");
            foreach (var file in CorrelatedRequestsRule.ThirdParty.Keys)
                Assert.True(texts.Any(t => t.File == file && CorrelatedRequestsRule.Correlated(t.Sql).Count > 0),
                    $"STALE ROW {file}: CorrelatedRequestsRule.ThirdParty names it and no correlated subquery was found there. Delete the row.");

            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        private static ProductSqlText Text(string sql) => new("a.cs", "T.M", ProductSqlTexts.KindCs, sql, 1);

        /// <summary>The shapes the rule must name: the three wave 3 left (W3-04) and the two Config twins (S3-06).</summary>
        [Theory]
        [InlineData("SELECT s.session_id FROM sys.dm_exec_sessions s WITH (NOLOCK) OUTER APPLY (SELECT TOP (1) rq.* FROM sys.dm_exec_requests rq WITH (NOLOCK) WHERE rq.session_id = s.session_id ORDER BY rq.total_elapsed_time DESC) r", "s")]
        [InlineData("SELECT r.session_id, (SELECT COUNT(*) FROM sys.dm_exec_requests w WHERE w.blocking_session_id = r.session_id) FROM sys.dm_exec_requests r", "r")]
        [InlineData("SELECT r.session_id FROM sys.dm_exec_requests r OUTER APPLY (SELECT MAX(CAST(w2.wait_time AS bigint)) AS longest_ms FROM sys.dm_exec_requests w2 WHERE w2.blocking_session_id = r.session_id) w", "r")]
        [InlineData("SELECT 1 FROM sys.dm_exec_sessions s WHERE EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = s.session_id)", "s")]
        [InlineData("SELECT 1 FROM sys.dm_os_waiting_tasks w OUTER APPLY (SELECT TOP (1) rq.session_id, rq.sql_handle FROM sys.dm_exec_requests rq WHERE rq.session_id = w.blocking_session_id ORDER BY rq.total_elapsed_time DESC) br", "w")]
        public void Control_a_correlated_subquery_is_named_with_the_outer_alias(string sql, string outerAlias)
        {
            var finding = Assert.Single(CorrelatedRequestsRule.Correlated(sql));
            Assert.Equal(outerAlias, Assert.Single(finding.OuterAliases));
            Assert.Contains("CORRELATED READ OF sys.dm_exec_requests", Assert.Single(CorrelatedRequestsRule.Judge(new[] { Text(sql) }, new List<string>())));
        }

        /// <summary>The joined forms the rule must NOT name.</summary>
        [Theory]
        [InlineData("SELECT s.session_id FROM sys.dm_exec_sessions s LEFT JOIN (SELECT br.blocking_session_id, COUNT(DISTINCT br.session_id) AS blocked_count FROM sys.dm_exec_requests br WITH (NOLOCK) WHERE br.blocking_session_id > 0 AND br.session_id <> br.blocking_session_id GROUP BY br.blocking_session_id) blk ON blk.blocking_session_id = s.session_id")]
        [InlineData("SELECT 1 FROM sys.dm_exec_sessions s LEFT JOIN (SELECT DISTINCT r.session_id FROM sys.dm_exec_requests r) req ON req.session_id = s.session_id WHERE req.session_id IS NULL")]
        [InlineData("SELECT 1 FROM sys.dm_os_waiting_tasks w LEFT JOIN (SELECT rq.session_id, rq.sql_handle, ROW_NUMBER() OVER (PARTITION BY rq.session_id ORDER BY rq.total_elapsed_time DESC) AS n FROM sys.dm_exec_requests rq) br ON br.session_id = w.blocking_session_id AND br.n = 1")]
        [InlineData("SELECT MAX(r.total_elapsed_time) / 1000.0 AS value FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) st LEFT JOIN (SELECT w2.blocking_session_id, MAX(CAST(w2.wait_time AS bigint)) AS longest_ms FROM sys.dm_exec_requests w2 WHERE w2.blocking_session_id > 0 GROUP BY w2.blocking_session_id) w ON w.blocking_session_id = r.session_id WHERE st.dbid = DB_ID(N'msdb') AND r.session_id <> @@SPID")]
        [InlineData("SELECT COUNT(*) AS value FROM sys.dm_exec_requests WHERE blocking_session_id > 0")]
        [InlineData("IF EXISTS (SELECT 1 FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id WHERE r.session_id = @@SPID) SELECT 1")]
        [InlineData("-- (SELECT 1 FROM sys.dm_exec_requests w WHERE w.session_id = s.session_id)\nSELECT 1")]
        public void Control_a_joined_or_uncorrelated_read_is_not_named(string sql)
        {
            Assert.Empty(CorrelatedRequestsRule.Judge(new[] { Text(sql) }, new List<string>()));
        }
    }

    /// <summary>
    /// K4, THE SHIPPED BODIES THIS LANE'S STAGE A1 CHANGED: alert agent_job_history_limiter_long and panel live.blocking.
    /// Same rule as the census above (<see cref="CorrelatedRequestsRule"/>), over the Config JSON files only, so it is
    /// red before the change and green after it whatever the C# readers do. At the lane's base the alert ran an OUTER
    /// APPLY over the requests per limiter request, and the panel two OUTER APPLY (SELECT TOP (1) ...) per waiting task.
    /// </summary>
    public sealed class CorrelatedExecRequestsShippedBodyTests
    {
        private readonly ITestOutputHelper _out;

        public CorrelatedExecRequestsShippedBodyTests(ITestOutputHelper output) => _out = output;

        private static List<ProductSqlText> ConfigBodies() =>
            ProductSqlTexts.ReadShippedFiles().Where(t => t.Kind == ProductSqlTexts.KindJson).ToList();

        [Fact]
        public void No_shipped_config_body_runs_a_subquery_over_dm_exec_requests_per_row()
        {
            var texts = ConfigBodies();
            var seen = new List<string>();
            var problems = CorrelatedRequestsRule.Judge(texts, seen);
            foreach (var line in seen) _out.WriteLine("SUBQUERY " + line);

            Assert.True(texts.Any(t => t.Sql.IndexOf("sys.dm_exec_requests", StringComparison.OrdinalIgnoreCase) >= 0),
                "liveness: no Config JSON body names sys.dm_exec_requests");
            Assert.True(problems.Count == 0, $"{problems.Count} problem(s):{Environment.NewLine}" + string.Join(Environment.NewLine, problems));
        }

        /// <summary>The two changed bodies read the requests once, in a derived table joined on the session id.</summary>
        [Theory]
        [InlineData("Config/alert-definitions.json::agent_job_history_limiter_long:query",
            "LEFT JOIN (SELECT w2.blocking_session_id, MAX(CAST(w2.wait_time AS bigint)) AS longest_ms FROM sys.dm_exec_requests w2 WHERE w2.blocking_session_id > 0 GROUP BY w2.blocking_session_id) w ON w.blocking_session_id = r.session_id")]
        [InlineData("Config/dashboard-config.json::live/live.blocking:sqlServer",
            "LEFT JOIN (SELECT rq.session_id, rq.sql_handle, ROW_NUMBER() OVER (PARTITION BY rq.session_id ORDER BY rq.total_elapsed_time DESC) AS n FROM sys.dm_exec_requests rq) br ON br.session_id = w.blocking_session_id AND br.n = 1")]
        [InlineData("Config/dashboard-config.json::live/live.blocking:sqlServer",
            "LEFT JOIN sys.dm_exec_requests r ON r.session_id = w.session_id")]
        public void A_changed_body_joins_the_requests_once(string key, string joinedForm)
        {
            var text = ConfigBodies().SingleOrDefault(t => t.Key == key);
            Assert.True(text != null, $"liveness: {key} was not found among the Config JSON texts");
            Assert.Contains(joinedForm, text!.Sql, StringComparison.Ordinal);
            Assert.Empty(CorrelatedRequestsRule.Correlated(text.Sql));
        }
    }
}
