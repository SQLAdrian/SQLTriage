/* In the name of God, the Merciful, the Compassionate */

// ── lane bundle-alert-windows, 2026-10-26: job-history windows keyed on END time, censused by STRUCTURE ──
//
// THE INVARIANT. msdb.dbo.sysjobhistory's run_date/run_time is when a run STARTED. A window that asks "did this run
// happen in the last N minutes" must ask when it FINISHED: start plus run_duration (HHMMSS), else a run longer than
// the window is never seen (a job that fails after 6 minutes is missed by a 5-minute window on its start, for ever).
// So, for EVERY shipped alert query and EVERY shipped dashboard panel body that reads sysjobhistory (enumerated from
// the shipped Config/alert-definitions.json and the embedded Config/dashboard-config.json, never hand-listed): every
// comparison that puts a LOWER bound relative to GETDATE() on a time computed from sysjobhistory (x > DATEADD(...,
// GETDATE()), x >= ..., or the mirror) must compute it from run_duration as well, never from run_date/run_time
// alone and never from msdb.dbo.agent_datetime(run_date, run_time) alone. A column of a CROSS APPLY / derived table is
// resolved to its expression first. An UPPER bound on the start (started <= GETDATE()) is fine: it is the other half
// of an overlap test.
//
// It reads the ScriptDom syntax tree (TSql160Parser via AlertQueryCensusSource.Parse), not characters. The C# site
// Pages/AgentJobTimeline.razor (JobHistoryQuery) is held by Gated/AgentJobTimelineWindowCensusTests with this reader.
//
// SET (3) (lane bundle-client-run-scripts-and-client-asks, 2026-11-28): every shipped .sql file
// (ShippedSqlOperatorCensusTests.ShippedSqlFiles, the csproj item tree) whose text names sysjobhistory, read batch by
// batch (the parser's GO split, not a text split: "03. dba quick view.sql" carries a GO inside a comment). The
// third-party First Responder Kit files are excepted BY NAME (ThirdParty below; each must still ship and exist). The
// quick view must hold at least one lower bound, so set (3) can never go vacuous. A "now" side may be a VARIABLE: it
// is resolved through its DECLARE initialiser and every SET @v = / SELECT @v = assignment in the SAME batch (the quick
// view's window is "@filterdate", SET to GETDATE()-1). Not seen: a job time held in a variable on the BOUNDED side,
// and a sysjobhistory read inside dynamic SQL (a string literal is not parsed here). Read 2026-11-28:
// SQLDBA.ORG.sp_triage.sql reads it in the open only for the history limiter's oldest row (no window), and its failed
// job section reads it inside dynamic SQL (latest instance per job and step, no window).
// OUT OF THE CENSUS, named: Components/Shared/DynamicDashboard.razor:2659,2668 (display and sort order on the start,
// no window), and Config/code_enhanced_final_validated.json (not shipped: SQLTriage.csproj Content Remove; no window).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class JobHistoryWindowCensusTests
    {
        private readonly ITestOutputHelper _out;
        public JobHistoryWindowCensusTests(ITestOutputHelper output) => _out = output;

        internal sealed class Report
        {
            public bool ReadsJobHistory;
            public int LowerBounds;
            public List<string> Violations = new();
        }

        /// <summary>Every shipped body that reads sysjobhistory, as (site, sql).</summary>
        internal static List<(string Site, string Sql)> ShippedBodies()
        {
            var bodies = new List<(string, string)>();
            foreach (var a in AlertQueryCensusSource.Shipped())
                if (!string.IsNullOrEmpty(a.Query)) bodies.Add(("alert " + a.Id, a.Query!));
            var panels = JsonNode.Parse(ShippedConfigBodyHistoryCensusTests.ShippedPanelsJson())!;
            foreach (var d in panels["dashboards"]!.AsArray())
                foreach (var p in d!["panels"]?.AsArray() ?? new JsonArray())
                    foreach (var field in new[] { "sqlServer", "sqlServerLegacy" })
                        if (p!["query"]?[field] is JsonValue v && v.TryGetValue<string>(out var sql) && !string.IsNullOrEmpty(sql))
                            bodies.Add(($"panel {(string?)d["id"]}/{(string?)p["id"]}.{field}", sql));
            return bodies;
        }

        [Fact]
        public void Every_shipped_job_history_window_is_keyed_on_the_end_of_the_run()
        {
            var problems = new List<string>();
            int readers = 0, bounds = 0;
            foreach (var (site, sql) in ShippedBodies())
            {
                var r = Census(site, sql);
                if (!r.ReadsJobHistory) continue;
                readers++;
                bounds += r.LowerBounds;
                _out.WriteLine($"{site}\tlowerBoundsOnAJobTime={r.LowerBounds}\tviolations={r.Violations.Count}");
                problems.AddRange(r.Violations);
            }
            _out.WriteLine($"bodies reading sysjobhistory: {readers}; lower bounds on a job time checked: {bounds}");
            // Non-vacuity: agent_job_failure, agent_job_completion and the three 24-hour job panels each hold one.
            Assert.True(bounds >= 5, $"only {bounds} lower bounds on a job-history time were found; the census read nothing it should");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        /// <summary>Set (3)'s exceptions, BY NAME: (file as ShippedSqlFiles spells it, why). Each must still ship and exist.</summary>
        internal static readonly (string File, string Reason)[] ThirdParty =
        {
            (@"BPScripts\Install-All-Scripts.sql", "the First Responder Kit, third-party, shipped as stock (ShippedBPScriptRevisions.cs); not ours to change"),
            (@"scripts\sp_Blitz.sql", "the First Responder Kit's sp_Blitz, third-party; not ours to change"),
        };

        internal const string QuickView = @"BPScripts\03. dba quick view.sql";

        /// <summary>Set (3): every shipped .sql file whose text names sysjobhistory, less ThirdParty, as (site, sql).</summary>
        internal static List<(string Site, string Sql)> ShippedSqlFileBodies()
        {
            var bodies = new List<(string, string)>();
            foreach (var file in ShippedSqlOperatorCensusTests.ShippedSqlFiles())
            {
                if (ThirdParty.Any(t => t.File.Equals(file, StringComparison.OrdinalIgnoreCase))) continue;
                var text = File.ReadAllText(Path.Combine(FrkContractTests.RepoRoot(), file));
                if (text.IndexOf("sysjobhistory", StringComparison.OrdinalIgnoreCase) >= 0) bodies.Add((file, text));
            }
            return bodies;
        }

        [Fact]
        public void Every_shipped_sql_file_job_history_window_is_keyed_on_the_end_of_the_run()
        {
            var shipped = ShippedSqlOperatorCensusTests.ShippedSqlFiles();
            foreach (var (file, _) in ThirdParty)
            {
                Assert.True(shipped.Contains(file, StringComparer.OrdinalIgnoreCase), $"{file} is excepted by name, but the csproj no longer ships it: remove the exception");
                Assert.True(File.Exists(Path.Combine(FrkContractTests.RepoRoot(), file)), $"{file} is excepted by name, but it is not on disk");
            }

            var problems = new List<string>();
            var quickViewBounds = -1;
            foreach (var (site, sql) in ShippedSqlFileBodies())
            {
                var r = Census(site, sql);
                _out.WriteLine($"{site}\treadsJobHistory={r.ReadsJobHistory}\tlowerBoundsOnAJobTime={r.LowerBounds}\tviolations={r.Violations.Count}");
                problems.AddRange(r.Violations);
                if (site.Equals(QuickView, StringComparison.OrdinalIgnoreCase)) quickViewBounds = r.LowerBounds;
            }
            // Non-vacuity: the quick view's failed-job window (WHERE ... >= @filterdate) is one lower bound.
            Assert.True(quickViewBounds >= 1, $"{QuickView}: {quickViewBounds} lower bounds on a job-history time were found (-1: the file was not read); set (3) read nothing it should");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        }

        [Theory]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(MINUTE, -5, GETDATE())", 1)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE DATEADD(MINUTE, -5, GETDATE()) < msdb.dbo.agent_datetime(h.run_date, h.run_time)", 1)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE h.run_date >= CONVERT(int, CONVERT(char(8), DATEADD(DAY, -2, GETDATE()), 112))", 1)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h CROSS APPLY (SELECT DATEADD(SECOND, h.run_time % 100, CONVERT(datetime, CONVERT(char(8), h.run_date), 112)) AS t) x WHERE x.t > DATEADD(HOUR, -24, GETDATE())", 1)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h CROSS APPLY (SELECT DATEADD(SECOND, h.run_duration % 100, DATEADD(SECOND, h.run_time % 100, CONVERT(datetime, CONVERT(char(8), h.run_date), 112))) AS ended) x WHERE x.ended > DATEADD(SECOND, -3660, GETDATE())", 0)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h CROSS APPLY (SELECT CONVERT(datetime, CONVERT(char(8), h.run_date), 112) AS started) s WHERE s.started <= GETDATE()", 0)]
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE DATEADD(SECOND, (h.run_duration / 10000) * 3600 + ((h.run_duration / 100) % 100) * 60 + h.run_duration % 100, msdb.dbo.agent_datetime(h.run_date, h.run_time)) > DATEADD(HOUR, -24, GETDATE())", 0)]
        // A start-keyed bound with run_duration elsewhere in the WHERE is still a window finding (gate G7).
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE msdb.dbo.agent_datetime(h.run_date, h.run_time) > DATEADD(HOUR, -24, GETDATE()) AND h.run_duration > 0", 1)]
        // Raw run_duration as DATEADD seconds passes here: JobHistoryDurationUnitsCensusTests flags it (gate G7).
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE DATEADD(SECOND, h.run_duration, msdb.dbo.agent_datetime(h.run_date, h.run_time)) > DATEADD(HOUR, -24, GETDATE())", 0)]
        // KNOWN LIMIT, passes: a lone decode term as the seconds (neither census sees it; no shipped instance, gate G7).
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE DATEADD(SECOND, h.run_duration % 100, msdb.dbo.agent_datetime(h.run_date, h.run_time)) > DATEADD(HOUR, -24, GETDATE())", 0)]
        // KNOWN LIMIT, passes: a DATEDIFF-form window is not read as a lower bound (no shipped instance, gate G7).
        [InlineData("SELECT COUNT(*) FROM msdb.dbo.sysjobhistory h WHERE DATEDIFF(HOUR, msdb.dbo.agent_datetime(h.run_date, h.run_time), GETDATE()) <= 24", 0)]
        public void The_reader_flags_a_lower_bound_on_the_start_and_passes_one_on_the_end(string sql, int expectedViolations)
        {
            var r = Census("self-test", sql);
            foreach (var v in r.Violations) _out.WriteLine(v);
            Assert.True(r.ReadsJobHistory);
            Assert.Equal(expectedViolations, r.Violations.Count);
        }

        private const string StartBound = "msdb.dbo.agent_datetime(jh.run_date, jh.run_time) >= @f";
        private const string EndBound = "DATEADD(SECOND, (jh.run_duration / 10000) * 3600 + ((jh.run_duration / 100) % 100) * 60 + jh.run_duration % 100, msdb.dbo.agent_datetime(jh.run_date, jh.run_time)) >= @f";
        private const string FromHistory = " SELECT COUNT(*) FROM msdb.dbo.sysjobhistory jh WHERE ";

        [Theory]
        [InlineData("DECLARE @f datetime; SET @f = GETDATE()-1;" + FromHistory + StartBound, 1, 1)]
        [InlineData("DECLARE @f datetime; SET @f = GETDATE()-1;" + FromHistory + EndBound, 1, 0)]
        [InlineData("DECLARE @f datetime = DATEADD(HOUR, -24, GETDATE());" + FromHistory + StartBound, 1, 1)]
        [InlineData("DECLARE @f datetime; SELECT @f = GETDATE() - 1;" + FromHistory + StartBound, 1, 1)]
        [InlineData("DECLARE @a datetime = GETDATE(); DECLARE @f datetime = DATEADD(DAY, -1, @a);" + FromHistory + StartBound, 1, 1)]
        [InlineData("DECLARE @f datetime = '20260101';" + FromHistory + StartBound, 0, 0)]
        [InlineData("DECLARE @f datetime = GETDATE() - 1;\nGO\nDECLARE @f datetime = '20260101';" + FromHistory + StartBound, 0, 0)]
        [InlineData("DECLARE @f datetime; SET @f = @f;" + FromHistory + StartBound, 0, 0)]
        public void The_reader_resolves_a_variable_window_through_its_assignments_in_the_same_batch(string sql, int expectedLowerBounds, int expectedViolations)
        {
            var r = Census("self-test", sql);
            foreach (var v in r.Violations) _out.WriteLine(v);
            Assert.True(r.ReadsJobHistory);
            Assert.Equal(expectedLowerBounds, r.LowerBounds);
            Assert.Equal(expectedViolations, r.Violations.Count);
        }

        // ── the reader ──────────────────────────────────────────────────────────────────────────────

        internal static Report Census(string site, string sql)
        {
            var r = new Report();
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            if (script == null || errors.Count > 0)
            {
                // A body that does not parse cannot be shown to window on the end; it fails only if it names the table.
                r.ReadsJobHistory = sql.IndexOf("sysjobhistory", StringComparison.OrdinalIgnoreCase) >= 0;
                if (r.ReadsJobHistory) r.Violations.Add($"{site}: does not parse ({AlertQueryCensusSource.DescribeParseErrors(errors)}), so its job-history window cannot be read");
                return r;
            }
            // One batch at a time (the parser's GO split): a T-SQL variable lives only in its own batch.
            foreach (var batch in script.Batches)
            {
                var c = new Collector();
                batch.Accept(c);
                if (!c.ReadsJobHistory) continue;
                r.ReadsJobHistory = true;

                foreach (var cmp in c.Comparisons)
                {
                    ScalarExpression? bounded = null;
                    var t = cmp.ComparisonType;
                    if ((t is BooleanComparisonType.GreaterThan or BooleanComparisonType.GreaterThanOrEqualTo) && IsNowRelative(cmp.SecondExpression, c.Assigned)) bounded = cmp.FirstExpression;
                    else if ((t is BooleanComparisonType.LessThan or BooleanComparisonType.LessThanOrEqualTo) && IsNowRelative(cmp.FirstExpression, c.Assigned)) bounded = cmp.SecondExpression;
                    if (bounded == null || IsNowRelative(bounded, c.Assigned)) continue;

                    var refs = new Refs();
                    Resolve(bounded, c.DerivedColumns, refs, 0);
                    // agent_datetime(run_date, run_time) is the START; plus a run_duration decode it is the END (the
                    // quick view's form, 2026-11-28). The decode's units are JobHistoryDurationUnitsCensusTests' rule.
                    var startOnly = (refs.AgentDatetime || refs.Columns.Contains("run_date") || refs.Columns.Contains("run_time")) && !refs.Columns.Contains("run_duration");
                    var jobTime = refs.AgentDatetime || refs.Columns.Contains("run_date") || refs.Columns.Contains("run_time") || refs.Columns.Contains("run_duration");
                    if (!jobTime) continue;
                    r.LowerBounds++;
                    if (startOnly)
                        r.Violations.Add($"{site}:{cmp.StartLine}: [{Text(sql, cmp)}] bounds the run's START (run_date/run_time{(refs.AgentDatetime ? " via agent_datetime" : "")}, no run_duration), so a run longer than the window is never seen; window on its end, start + run_duration");
                }
            }
            return r;
        }

        private sealed class Refs
        {
            public readonly HashSet<string> Columns = new(StringComparer.OrdinalIgnoreCase);
            public bool AgentDatetime;
        }

        private static void Resolve(TSqlFragment e, Dictionary<string, ScalarExpression> derived, Refs refs, int depth)
        {
            if (depth > 8) return;
            var v = new RefVisitor();
            e.Accept(v);
            refs.AgentDatetime |= v.AgentDatetime;
            foreach (var col in v.Columns)
            {
                var ids = col.MultiPartIdentifier?.Identifiers;
                if (ids == null || ids.Count == 0) continue;
                var name = ids[^1].Value;
                refs.Columns.Add(name);
                var key = ids.Count >= 2 ? ids[^2].Value + "." + name : name;
                if (derived.TryGetValue(key, out var expression)) Resolve(expression, derived, refs, depth + 1);
            }
        }

        /// <summary>True when the expression reads the clock, directly or through a variable whose DECLARE initialiser
        /// or any SET/SELECT assignment in the same batch does (followed through chains; each variable once, so a
        /// self-assignment ends).</summary>
        private static bool IsNowRelative(ScalarExpression e, Dictionary<string, List<ScalarExpression>> assigned) =>
            IsNowRelative(e, assigned, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        private static bool IsNowRelative(ScalarExpression e, Dictionary<string, List<ScalarExpression>> assigned, HashSet<string> seen)
        {
            var v = new RefVisitor();
            e.Accept(v);
            if (v.Now) return true;
            foreach (var name in v.Variables)
                if (seen.Add(name) && assigned.TryGetValue(name, out var values))
                    foreach (var value in values)
                        if (IsNowRelative(value, assigned, seen)) return true;
            return false;
        }

        private static string VariableKey(string name) => name.TrimStart('@');

        private static string Text(string sql, TSqlFragment f) =>
            f.StartOffset >= 0 && f.StartOffset + f.FragmentLength <= sql.Length ? sql.Substring(f.StartOffset, f.FragmentLength) : "";

        private sealed class RefVisitor : TSqlFragmentVisitor
        {
            public readonly List<ColumnReferenceExpression> Columns = new();
            public readonly List<string> Variables = new();
            public bool Now;
            public bool AgentDatetime;

            public override void ExplicitVisit(ColumnReferenceExpression node)
            {
                Columns.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(VariableReference node)
            {
                if (node.Name is { } name) Variables.Add(VariableKey(name));
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                var name = node.FunctionName?.Value;
                if (name is not null && (name.Equals("GETDATE", StringComparison.OrdinalIgnoreCase) || name.Equals("SYSDATETIME", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("GETUTCDATE", StringComparison.OrdinalIgnoreCase) || name.Equals("SYSUTCDATETIME", StringComparison.OrdinalIgnoreCase)))
                    Now = true;
                if (name is not null && name.Equals("agent_datetime", StringComparison.OrdinalIgnoreCase)) AgentDatetime = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ParameterlessCall node)
            {
                if (node.ParameterlessCallType == ParameterlessCallType.CurrentTimestamp) Now = true;
                base.ExplicitVisit(node);
            }
        }

        private sealed class Collector : TSqlFragmentVisitor
        {
            public bool ReadsJobHistory;
            public readonly List<BooleanComparisonExpression> Comparisons = new();
            public readonly Dictionary<string, ScalarExpression> DerivedColumns = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Variable (without its @) -> every value assigned to it in this batch.</summary>
            public readonly Dictionary<string, List<ScalarExpression>> Assigned = new(StringComparer.OrdinalIgnoreCase);

            private void Assign(string? name, ScalarExpression? value)
            {
                if (name is null || value is null) return;
                var key = VariableKey(name);
                if (!Assigned.TryGetValue(key, out var values)) Assigned[key] = values = new List<ScalarExpression>();
                values.Add(value);
            }

            public override void ExplicitVisit(DeclareVariableElement node)
            {
                Assign(node.VariableName?.Value, node.Value);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                Assign(node.Variable?.Name, node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectSetVariable node)
            {
                Assign(node.Variable?.Name, node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (string.Equals(node.SchemaObject?.BaseIdentifier?.Value, "sysjobhistory", StringComparison.OrdinalIgnoreCase)) ReadsJobHistory = true;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(BooleanComparisonExpression node)
            {
                Comparisons.Add(node);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QueryDerivedTable node)
            {
                var alias = node.Alias?.Value;
                if (alias != null && node.QueryExpression is QuerySpecification q)
                    foreach (var s in q.SelectElements.OfType<SelectScalarExpression>())
                        if (s.ColumnName?.Value is { } col) DerivedColumns[alias + "." + col] = s.Expression;
                base.ExplicitVisit(node);
            }
        }
    }
}
