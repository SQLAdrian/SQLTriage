/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane live-pain-now, stage C (2026-09-27): the shipped live panels whose query was wrong for a reason the
    /// review measured (REV §3, meta evidence/live-dashboard-review-2026-09-27). Each test reads the EMBEDDED
    /// catalogue (what the binary ships and what DashboardConfigMigrator re-bases installs onto) and checks the
    /// query's SHAPE through the T-SQL syntax tree (ScriptDom), never by pattern over the text, except where a
    /// test says otherwise. Delivery to existing installs is DashboardConfigMigratorCluster5Tests; the live runs
    /// on OLD2017, NEW2022 and AG2 are evidence under meta evidence/live-pain-now-2026-09-27/builderC.
    /// </summary>
    public class DashboardPanelQueryCorrectionTests
    {
        private static IReadOnlyDictionary<string, JsonObject> Panels()
        {
            var json = DashboardConfigMigrator.ReadShippedDefaults()
                ?? throw new InvalidOperationException("the shipped dashboard catalogue is not embedded");
            var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var dashboardNode in JsonNode.Parse(json)!.AsObject()["dashboards"]!.AsArray())
            {
                var dashboard = dashboardNode!.AsObject();
                var id = dashboard["id"]?.GetValue<string>() ?? "";
                foreach (var panel in DashboardConfigMigrator.EnumerateDashboardPanels(dashboard))
                    map[id + "/" + panel["id"]?.GetValue<string>()] = panel;
            }
            return map;
        }

        private static JsonObject Panel(string key)
        {
            Assert.True(Panels().TryGetValue(key, out var panel), key + " is not in the shipped dashboard catalogue.");
            return panel!;
        }

        private static string Sql(string key) => Panel(key)["query"]?["sqlServer"]?.GetValue<string>() ?? "";
        private static string Description(string key) => Panel(key)["description"]?.GetValue<string>() ?? "";

        private sealed class AllNodes : TSqlFragmentVisitor
        {
            public List<TSqlFragment> Nodes { get; } = new();
            public override void Visit(TSqlFragment node) => Nodes.Add(node);
        }

        private static List<TSqlFragment> Nodes(TSqlFragment fragment)
        {
            var v = new AllNodes();
            fragment.Accept(v);
            return v.Nodes;
        }

        private static List<TSqlFragment> Parse(string sql, string what)
        {
            var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
            Assert.True(errors.Count == 0,
                what + " does not parse: " + string.Join("; ", errors.Select(e => $"line {e.Line}: {e.Message}")));
            return Nodes(tree);
        }

        private static string Last(ColumnReferenceExpression c) =>
            c.MultiPartIdentifier?.Identifiers.Count > 0
                ? c.MultiPartIdentifier.Identifiers[c.MultiPartIdentifier.Identifiers.Count - 1].Value
                : "";

        private static bool IsCall(ScalarExpression? e, string name) =>
            e is FunctionCall f && string.Equals(f.FunctionName?.Value, name, StringComparison.OrdinalIgnoreCase);

        private static bool IsColumn(ScalarExpression? e, string name) =>
            e is ColumnReferenceExpression c && string.Equals(Last(c), name, StringComparison.OrdinalIgnoreCase);

        // ── C1. live.deadlocks keeps showing deadlocks a day after the instance starts ────────────────

        /// <summary>
        /// The panel filtered on <c>s.create_time</c>, the START of the system_health session, against UTC, so it
        /// emptied about a day after SQL Server started however recent the deadlock (REV §3 H4; PROVED on NEW2022,
        /// create_time 2026-09-26 18:54:38). It now filters each EVENT on its own timestamp, which is UTC. Mutation
        /// c1 restores the create_time predicate and must turn this red.
        ///
        /// <para>THE SOURCE IS THE EVENT FILE, NOT THE RING BUFFER (PROVED 2026-09-27, meta
        /// evidence/live-pain-now-2026-09-27/builderC/probe-dl2/). The XML <c>sys.dm_xe_session_targets</c> returns
        /// for system_health's ring buffer was TRUNCATED on OLD2017, NEW2022 and AG2 (truncated=1, about 2,700 of
        /// 4,769-5,000 events) and held only the OLDEST events: a deadlock seeded on AG2 at 09:55:39 UTC was in the
        /// event file and absent from the ring-buffer XML after 160 s. Shredding that XML also cost 0.3-0.5 s CPU
        /// even when cast once, and the first fix, which shredded it per event, TIMED OUT at 90 s on OLD2017 and
        /// NEW2022 (probe/probe-run1-killed.log). The event-file read found the deadlock in 110 ms CPU.</para>
        /// </summary>
        [Fact]
        public void Deadlocks_filters_on_the_event_timestamp_not_the_session_start()
        {
            var nodes = Parse(Sql("live/live.deadlocks"), "live/live.deadlocks");

            Assert.DoesNotContain(nodes.OfType<ColumnReferenceExpression>(), c => IsColumn(c, "create_time"));

            Assert.Contains(nodes.OfType<SchemaObjectFunctionTableReference>(),
                t => t.SchemaObject.BaseIdentifier.Value.Equals("fn_xe_file_target_read_file", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(nodes.OfType<NamedTableReference>(),
                t => t.SchemaObject.BaseIdentifier.Value.Equals("dm_xe_session_targets", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(nodes.OfType<BooleanComparisonExpression>(), b =>
                IsColumn(b.FirstExpression, "object_name") && b.SecondExpression is StringLiteral s && s.Value == "xml_deadlock_report");

            // event_time is the event's own @timestamp (UTC), and it is what the window compares with UTC now.
            Assert.Contains(nodes.OfType<SelectScalarExpression>(), s => s.ColumnName?.Value == "event_time"
                && s.Expression is FunctionCall f && IsCall(f, "value")
                && f.Parameters.Count == 2 && f.Parameters[0] is StringLiteral path && path.Value == "(event/@timestamp)[1]");
            var eventTimeFilters = nodes.OfType<BooleanComparisonExpression>().Where(b =>
                b.ComparisonType == BooleanComparisonType.GreaterThan
                && IsColumn(b.FirstExpression, "event_time")
                && Nodes(b.SecondExpression).OfType<FunctionCall>().Any(g => IsCall(g, "SYSUTCDATETIME")))
                .ToList();
            Assert.Single(eventTimeFilters);
        }

        // ── C3. dbh.security_overview runs on SQL Server 2016 and 2017 ────────────────────────────────

        /// <summary>
        /// <c>sys.databases.is_accelerated_database_recovery_on</c> exists from SQL Server 2019. Referenced in the
        /// batch it is a COMPILE error (207) on 2017, PROVED on OLD2017, and the whole panel failed. It is now read
        /// only inside dynamic SQL chosen by <c>COL_LENGTH</c>. This test rebuilds BOTH dynamic statements from the
        /// batch's own literals and parses each.
        /// </summary>
        [Fact]
        public void Security_overview_reads_the_ADR_column_only_through_dynamic_SQL_gated_on_COL_LENGTH()
        {
            const string adrColumn = "is_accelerated_database_recovery_on";
            var nodes = Parse(Sql("livedbhealth/dbh.security_overview"), "livedbhealth/dbh.security_overview");

            Assert.DoesNotContain(nodes.OfType<ColumnReferenceExpression>(), c => IsColumn(c, adrColumn));
            Assert.Contains(nodes.OfType<FunctionCall>(), f => IsCall(f, "COL_LENGTH")
                && f.Parameters.Count == 2 && f.Parameters[1] is StringLiteral s && s.Value == adrColumn);
            Assert.Contains(nodes.OfType<ExecuteStatement>(), e => e.ExecuteSpecification.ExecutableEntity
                is ExecutableProcedureReference p
                && p.ProcedureReference.ProcedureReference.Name.BaseIdentifier.Value.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase));

            var declarations = nodes.OfType<DeclareVariableElement>().ToDictionary(d => d.VariableName.Value, StringComparer.OrdinalIgnoreCase);
            var adr = Assert.IsType<SearchedCaseExpression>(declarations["@adr"].Value);
            var without = Assert.IsType<StringLiteral>(Assert.Single(adr.WhenClauses).ThenExpression).Value;
            var with = Assert.IsType<StringLiteral>(adr.ElseExpression).Value;

            string Assemble(string adrText)
            {
                var sb = new StringBuilder();
                void Walk(ScalarExpression e)
                {
                    switch (e)
                    {
                        case BinaryExpression b when b.BinaryExpressionType == BinaryExpressionType.Add:
                            Walk(b.FirstExpression); Walk(b.SecondExpression); break;
                        case StringLiteral s: sb.Append(s.Value); break;
                        case VariableReference v when v.Name.Equals("@adr", StringComparison.OrdinalIgnoreCase): sb.Append(adrText); break;
                        default: throw new InvalidOperationException("unexpected piece in @sql: " + e.GetType().Name);
                    }
                }
                Walk(declarations["@sql"].Value);
                return sb.ToString();
            }

            var on2017 = Parse(Assemble(without), "the SQL Server 2017 statement");
            var on2019 = Parse(Assemble(with), "the SQL Server 2019+ statement");
            Assert.DoesNotContain(on2017.OfType<ColumnReferenceExpression>(), c => IsColumn(c, adrColumn));
            Assert.Contains(on2019.OfType<ColumnReferenceExpression>(), c => IsColumn(c, adrColumn));
            Assert.Contains(on2017.OfType<SelectScalarExpression>(), s => s.ColumnName?.Value == "ADR");
            Assert.Contains(on2019.OfType<SelectScalarExpression>(), s => s.ColumnName?.Value == "ADR");
        }

        // ── C4. The backup cards count a database with no backup even when backupset holds a NULL name ──

        /// <summary><c>x NOT IN (subquery)</c> is UNKNOWN for every row once the subquery returns one NULL, and
        /// <c>msdb.dbo.backupset.database_name</c> is nullable, so the card could read 0 while databases had no
        /// backup. A correlated NOT EXISTS has no such case.</summary>
        [Theory]
        [InlineData("backuphealth/backuphealth.no_full_backup")]
        [InlineData("backuphealth/backuphealth.no_log_backup")]
        public void Backup_cards_use_a_correlated_NOT_EXISTS_over_backupset(string key)
        {
            var nodes = Parse(Sql(key), key);
            Assert.DoesNotContain(nodes.OfType<InPredicate>(), p => p.NotDefined && p.Subquery != null);
            Assert.Contains(nodes.OfType<BooleanNotExpression>(), n => n.Expression is ExistsPredicate);
            Assert.Contains(nodes.OfType<BooleanComparisonExpression>(), b =>
                (IsColumn(b.FirstExpression, "database_name") && IsColumn(b.SecondExpression, "name"))
                || (IsColumn(b.FirstExpression, "name") && IsColumn(b.SecondExpression, "database_name")));
        }

        // ── C5. Index panels: every row belongs to the database the panel runs in, and they say so ──────

        /// <summary>Both joined a SERVER-WIDE DMV to the current database's <c>sys.indexes</c> by object and
        /// index id, so rows from other databases dropped out or matched the wrong index (PROVED on NEW2022 from
        /// master: 158 of 160 usage rows dropped, 2 matched to wrong names). The fragmentation scan also read
        /// every index of every database to show one database's.</summary>
        [Fact]
        public void Index_panels_restrict_the_server_wide_DMV_to_the_current_database()
        {
            var frag = Parse(Sql("liveindexes/liveindexes.fragmentation"), "liveindexes.fragmentation");
            var scan = Assert.Single(frag.OfType<SchemaObjectFunctionTableReference>(),
                t => t.SchemaObject.BaseIdentifier.Value.Equals("dm_db_index_physical_stats", StringComparison.OrdinalIgnoreCase));
            Assert.True(IsCall(scan.Parameters[0], "DB_ID") && ((FunctionCall)scan.Parameters[0]).Parameters.Count == 0,
                "dm_db_index_physical_stats must be called with DB_ID() as its database argument");

            var unused = Parse(Sql("liveindexes/liveindexes.unused"), "liveindexes.unused");
            Assert.Contains(unused.OfType<BooleanComparisonExpression>(), b =>
                b.ComparisonType == BooleanComparisonType.Equals
                && ((IsColumn(b.FirstExpression, "database_id") && IsCall(b.SecondExpression, "DB_ID"))
                    || (IsColumn(b.SecondExpression, "database_id") && IsCall(b.FirstExpression, "DB_ID"))));
        }

        [Theory]
        [InlineData("liveindexes/liveindexes.fragmentation")]
        [InlineData("liveindexes/liveindexes.unused")]
        [InlineData("livedbhealth/dbh.compression_candidates")]
        [InlineData("livedbhealth/dbh.enterprise_features")]
        public void Panels_that_read_one_database_say_current_database(string key)
        {
            var description = Description(key);
            Assert.Contains("current database", description, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("across all", description, StringComparison.OrdinalIgnoreCase);
        }

        // ── C6. live.blocking shows the commonest head blocker and one row per blocked session ────────

        /// <summary>
        /// The panel joined <c>sys.dm_tran_locks</c> (a row per lock, so rows repeated) and took both statements
        /// from <c>sys.dm_exec_requests</c>, which has no row for a SLEEPING session holding an open transaction,
        /// the commonest head blocker (REV §3 H5). The blocker's text now falls back to the connection's most
        /// recent statement, and a window keeps one row per waiting session.
        ///
        /// <para>The column contract is read from its consumer, <c>Components/Shared/BlockingTreeViewer.razor</c>
        /// (its <c>Col("...")</c> calls): a CHARACTER scan of the component source, so a tripwire, not the
        /// guarantee. It must still find the seven names the viewer used at 40c2026.</para>
        /// </summary>
        [Fact]
        public void Blocking_chain_keeps_the_viewer_column_contract_and_reads_no_lock_table()
        {
            var nodes = Parse(Sql("live/live.blocking"), "live/live.blocking");

            var outer = nodes.OfType<QuerySpecification>().First();
            var output = outer.SelectElements.OfType<SelectScalarExpression>()
                .Select(s => s.ColumnName?.Value ?? (s.Expression is ColumnReferenceExpression c ? Last(c) : ""))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var viewer = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Components", "Shared", "BlockingTreeViewer.razor"));
            var contract = Regex.Matches(viewer, "Col\\(\"(\\w+)\"\\)").Select(m => m.Groups[1].Value).Distinct().ToList();
            Assert.True(contract.Count >= 7, "found " + contract.Count + " Col(\"...\") reads in BlockingTreeViewer.razor; 8 at 40c2026");
            foreach (var column in new[] { "WaitSpid", "BlockerSpid", "DatabaseName", "WaitType", "WaitDurationMs", "WaitStatement", "BlockerStatement" })
                Assert.Contains(column, contract);
            foreach (var column in contract)
                Assert.True(output.Contains(column), "live.blocking no longer returns " + column + ", which BlockingTreeViewer reads");

            Assert.DoesNotContain(nodes.OfType<NamedTableReference>(),
                t => t.SchemaObject.BaseIdentifier.Value.Equals("dm_tran_locks", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(nodes.OfType<NamedTableReference>(),
                t => t.SchemaObject.BaseIdentifier.Value.Equals("dm_exec_connections", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(nodes.OfType<ColumnReferenceExpression>(), c => IsColumn(c, "most_recent_sql_handle"));
            Assert.Contains(nodes.OfType<FunctionCall>(), f => IsCall(f, "ROW_NUMBER")
                && f.OverClause?.Partitions.Any(p => IsColumn(p, "session_id")) == true);
        }

        /// <summary>
        /// INV-F2 (fix round 1, 2026-09-28): <c>DatabaseName</c> is the database of the LOCKED RESOURCE, the meaning
        /// the 40c2026 body gave it (<c>DB_NAME(l.resource_database_id)</c>). The 327d4bb body gave the waiter's
        /// current database instead: PROVED on AG2, a waiter in master blocked on a tempdb key showed master, not
        /// tempdb (meta evidence/live-pain-now-2026-09-27/fix1/live-f2/dump.out, which also PROVED the
        /// <c>dbid=</c> token for a KEY and an OBJECT lock). The <c>dbid=</c> of
        /// <c>sys.dm_os_waiting_tasks.resource_description</c> comes FIRST; the waiter's database is only the
        /// fallback, LAST. <c>LockType</c> keeps the dm_tran_locks names (<c>KEY</c>, not <c>keylock</c>): a CASE over
        /// the token, never the raw token. Read through the syntax tree.
        /// </summary>
        [Fact]
        public void Blocking_chain_names_the_locked_resources_database_first()
        {
            var nodes = Parse(Sql("live/live.blocking"), "live/live.blocking");
            SelectScalarExpression Aliased(string alias) => nodes.OfType<SelectScalarExpression>()
                .Single(s => string.Equals(s.ColumnName?.Value, alias, StringComparison.OrdinalIgnoreCase));

            var db = Aliased("DatabaseName").Expression;
            Assert.True(IsCall(db, "DB_NAME"), "DatabaseName is not DB_NAME(...)");
            var coalesce = ((FunctionCall)db).Parameters.Single() as CoalesceExpression;
            Assert.True(coalesce != null, "DatabaseName must be DB_NAME(COALESCE(<the resource's dbid>, <the waiter's database>))");
            Assert.Contains(Nodes(coalesce!.Expressions[0]).OfType<ColumnReferenceExpression>(), c => IsColumn(c, "resource_description"));
            Assert.True(IsColumn(coalesce.Expressions[coalesce.Expressions.Count - 1], "database_id"),
                "the waiter's database_id is the fallback, and it comes last");
            Assert.Contains(nodes.OfType<StringLiteral>(), s => s.Value == " dbid=");

            Assert.IsAssignableFrom<CaseExpression>(Aliased("LockType").Expression);
        }

        /// <summary>
        /// Fix round 2 G5 (gate2 LOW-5): a LATCH waiter (<c>PAGELATCH_*</c>, <c>PAGEIOLATCH_*</c>) carries
        /// <c>resource_description</c> as <c>dbid:file:page</c> with no <c>dbid=</c> token, so the fcbe4ac body fell
        /// back to the waiter's own database and misread tempdb contention. The COALESCE is now exactly three: the
        /// <c>dbid=</c> token, then the leading integer of an <c>N:N:N</c> resource (a LIKE on resource_description,
        /// then TRY_CONVERT over LEFT up to the first colon), then the waiter's database_id. Read through the syntax
        /// tree. Format: Microsoft documents the latch resource as <c>&lt;db-id&gt;:&lt;file-id&gt;:&lt;page-in-file&gt;</c>
        /// (sys.dm_os_waiting_tasks, resource_description); the parse over literal strings and the live format are in
        /// meta evidence/live-pain-now-2026-09-27/fix2/live-g5/.
        /// </summary>
        [Fact]
        public void Blocking_chain_reads_a_latch_resources_leading_dbid_before_the_waiters_database()
        {
            var nodes = Parse(Sql("live/live.blocking"), "live/live.blocking");
            var db = nodes.OfType<SelectScalarExpression>()
                .Single(s => string.Equals(s.ColumnName?.Value, "DatabaseName", StringComparison.OrdinalIgnoreCase)).Expression;
            Assert.True(IsCall(db, "DB_NAME"), "DatabaseName is not DB_NAME(...)");
            var coalesce = ((FunctionCall)db).Parameters.Single() as CoalesceExpression;
            Assert.True(coalesce != null, "DatabaseName must be DB_NAME(COALESCE(...))");
            Assert.True(coalesce!.Expressions.Count == 3,
                "DatabaseName must read the dbid= token, then a latch resource's leading dbid, then the waiter's database");

            var latch = coalesce.Expressions[1];
            var like = Nodes(latch).OfType<LikePredicate>().SingleOrDefault();
            Assert.True(like != null, "the latch branch must test the N:N:N shape with LIKE");
            Assert.True(IsColumn(like!.FirstExpression, "resource_description"), "the LIKE must read resource_description");
            Assert.Equal("[0-9]%:[0-9]%:[0-9]%", (like.SecondExpression as StringLiteral)?.Value);
            Assert.NotEmpty(Nodes(latch).OfType<TryConvertCall>());
            Assert.NotEmpty(Nodes(latch).OfType<LeftFunctionCall>());
            Assert.Contains(Nodes(latch).OfType<StringLiteral>(), s => s.Value == ":");
            Assert.True(IsColumn(coalesce.Expressions[2], "database_id"), "the waiter's database_id is the fallback, and it comes last");
        }
    }
}
