/* In the name of God, the Merciful, the Compassionate */

// ── One database can never blank a per-database dashboard panel (lane dashboard-per-database-panels, 2026-11-18) ──
// ── and a panel that could not read every database says so (lane per-database-panels-partial-read-says-so, 2026-11-23) ──
//
// INVARIANT I-1. A dashboard panel whose SQL reads other databases by a name taken from sys.databases returns the rows of
// every database it can read. No single database's collation, state, name or permissions can make the whole panel fail.
// INVARIANT I-2 (the honesty twin). A panel that could read NO database it tried, while at least one failed, raises the
// last error instead of showing an empty result: a query that is broken everywhere must not look like "no rows".
// INVARIANT I-3 (2026-11-23). A panel that walks databases one at a time and could read SOME but not all of the databases it
// tried says so IN WHAT IT SHOWS: "1 database not read" / "N databases not read" (the words are the constants in
// Data/Models/PartialReadText.cs). It never shows a count, list or chart that reads as complete while a database it tried was
// not read, and no pre-filter (HAS_DBACCESS) drops a database the login cannot open without counting it.
// HISTORY: until 2026-11-23 the kind ReportPartialRead was named RaiseWhenNoneReadable and had no rules C5 and C6; those
// panels left an unreadable database out of the rows and showed nothing about it.
//
// WHY. Six panels built ONE statement for all databases (SELECT @sql = @sql + '... UNION ALL ' FROM sys.databases) and ran
// it once. One database the login could not open (Msg 916), one name holding ] or ' (Msg 102/105), or two databases whose
// text columns differ in collation (Msg 451 in the UNION ALL) failed the batch, and the panel showed a Data Load Warning
// for every database. Three more looped a cursor with no TRY, so one database going offline mid-loop (Msg 942) did the same.
// Fixing that (I-1) made a failed database vanish silently, and three security panels pre-filtered with HAS_DBACCESS, so a
// login that could open few databases saw a short list that looked complete (I-3).
//
// WHAT THIS CENSUS READS: STRUCTURE, not characters. Every panel's query.sqlServer and query.sqlServerLegacy in
// Config/dashboard-config.json, over OwnQueryCostCensusTests.LoadShippedDashboards() and DashboardDefinition.AllPanels()
// (flat panels and every tab's panels, enabled or not), is parsed by ScriptDom's TSql160Parser (AlertQueryCensusSource.Parse)
// and walked as a syntax tree. A parse error is a FAILURE naming the panel, never a skip.
//
// THE MEMBERS. A panel is a MEMBER when its batch has a table reference to sys.databases AND an EXEC that runs dynamic
// text: an ExecuteSpecification (a plain EXEC or INSERT ... EXEC alike) whose entity is a string list (EXEC(@sql)), a
// procedure variable (EXEC @p) or sp_executesql. Every member has a row in Reviewed below, by kind; a member with no row is
// red ("register it") and a row with no member is red (stale). livedbhealth/dbh.security_overview is NOT a member and has
// no row: its only sys.databases is inside a string literal (one server-level statement run through sys.sp_executesql), so no
// database name ever enters its dynamic text. Nine members are ReportPartialRead, two NameIt (they already name each
// unread database in a row, so I-3 holds), and one SwallowNoRaise: liveindexes.high_impact_missing, whose rows come from the
// server-wide sys.dm_db_missing_index_details and whose per-database loop only measures key order (its Create Script column
// says "not measured" for a database it could not read).
//
// THE RULES, per member, from the syntax tree:
//   C1  the databases are walked ONE AT A TIME. Kinds ReportPartialRead and NameIt: the batch has exactly one
//       DECLARE CURSOR whose SELECT names sys.databases, and every other sys.databases reference is inside the WHILE.
//       Kind SwallowNoRaise: no variable-assigning SELECT whose FROM names sys.databases (the one-statement-for-all shape).
//       The two forms differ because the SwallowNoRaise panel predates the skeleton and was reviewed by hand on
//       2026-11-18: it loops one database at a time inside TRY, but fills #mi from a JOIN to sys.databases first and cursors
//       over #mi, which the stricter form would refuse.
//   C2  every dynamic EXEC is inside the TRY block of a TRY...CATCH that is inside a WHILE.
//   C3  no string literal ends with [ or starts with ] (the '[' + name + ']' shape; a name goes in through QUOTENAME).
//   C4  (ReportPartialRead only) after the WHILE, at the top level of the batch, an IF comparing two variables to 0
//       whose block holds RAISERROR or THROW and then RETURN (I-2).
//   C5  (ReportPartialRead only; I-3) (a) the FAIL COUNTER is the one variable that a SET @x += 1 (or SET @x = @x + 1)
//       inside the CATCH block of a TRY...CATCH inside a WHILE increments: exactly one such variable. (b) The RESULT SELECT,
//       the last top-level SELECT of the batch that assigns no variable, uses the fail counter. (c) By the panel's
//       panelType: a StatCard's result SELECT has a column aliased [Not Read] (PartialReadText.ColumnName) that IS the fail
//       counter (bare, or in CAST/CONVERT); a DataGrid's result SELECT reads FROM a derived table that is a UNION ALL whose
//       FIRST branch has a [Database] column holding the fail counter's value (not only inside a CASE condition) and the
//       string literals PartialReadText.OneSuffix and PartialReadText.ManySuffix, and a WHERE that is fail counter > 0 (or
//       0 < fail counter), so the note shows exactly when a database failed; any other panelType has no place to say it and is red. (a), (b) and the aliases read structure; the literal
//       match in (c) is a structure match on StringLiteral nodes against the constants, not a character scan.
//       The grid also needs (R-a, 2026-11-24) a result ORDER BY whose FIRST key is a column reference to the alias of the
//       first branch's first select element, which is the integer literal 0 there and 1 in the second branch, so the note
//       row sorts first and a MaxRows cut never drops it; and (R-b) a column reference named [Database] in the result
//       SELECT's own select list, so the note is shown at all.
//   C6  (ReportPartialRead only; I-3) the DECLARE CURSOR whose SELECT names sys.databases holds no call to HAS_DBACCESS:
//       a database the login cannot open is tried and counted, not dropped. State filters (state, state_desc,
//       is_query_store_on, database_id) stay legal: an offline database is not a read this login could have made.
//       (R-c, 2026-11-24) Every other HAS_DBACCESS call is in the test of an IF whose THEN is RAISERROR or THROW (or a
//       BEGIN...END whose first statement is one), and that IF sits in the TRY block of a TRY...CATCH inside the WHILE,
//       so the CATCH counts the database (the VLF shape); an IF that skips the database with CONTINUE is red.
// NameIt panels never raise: their CATCH puts a row in the result that names the database. The SwallowNoRaise panel leaves
// a failed database out and never raises; that is pre-existing and recorded, not endorsed for a new panel.
//
// THE PROOF THAT THE RULES BITE is in this class and reads no shipped panel: The_body_each_changed_panel_shipped_before_goes_red
// takes the nine bodies dev fd6785f0 shipped and The_body_each_panel_shipped_at_a3a3a6f4_goes_red_on_C5 the nine bodies dev
// a3a3a6f4 shipped, both from Config/dashboard-config.superseded.json (found by SHA-256, so they are the shipped bodies, not
// hand copies), and A_specimen_goes_red_on_exactly_its_rules mutates two synthetic skeletons (a stat card and a grid).
// THE LIVE HALF (two databases whose text columns differ in collation, a login that cannot read one, a name with ] and ',
// a database going offline mid-loop) cannot run here: the unit suite has no SQL Server. It was proved on .\NEW2022 and
// .\OLD2017 by the lane (meta evidence/dashboard-per-database-panels-one-database-blanks-the-panel-2026-11-18/).
// The I-3 half (a login that cannot open most databases, a database held single-user, VIEW DATABASE STATE denied, and the
// dm_db_log_info spin of row S19) was proved on .\NEW2022 only, by lane per-database-panels-partial-read-says-so (meta
// evidence/per-database-panels-partial-read-says-so-2026-11-23/); OLD2017 untested.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class PerDatabasePanelIsolationCensusTests
    {
        internal enum Kind
        {
            /// <summary>K1: a database that cannot be read is left out of the rows AND counted in what the panel shows
            /// (I-3, rules C5 and C6); with none readable and one failed, the batch raises.</summary>
            ReportPartialRead,
            /// <summary>K2: a database that cannot be read is named in the result; never raises.</summary>
            NameIt,
            /// <summary>Pre-existing cursor + TRY panel that leaves a failed database out and never raises. One row:
            /// liveindexes.high_impact_missing, whose rows are server-wide and whose per-database read only measures key order.</summary>
            SwallowNoRaise,
        }

        /// <summary>THE REVIEWED TABLE: every member, keyed dashboard id/panel id, with its kind. A new per-database panel
        /// is written on the skeleton (see qs.forced_plans_list) and registered here as ReportPartialRead or NameIt.</summary>
        internal static readonly IReadOnlyDictionary<string, Kind> Reviewed = new Dictionary<string, Kind>(StringComparer.Ordinal)
        {
            ["querystore/qs.state_alert"] = Kind.ReportPartialRead,
            ["querystore/qs.forced_plans"] = Kind.ReportPartialRead,
            ["querystore/qs.forced_plans_list"] = Kind.ReportPartialRead,
            ["querystore/qs.regressed_queries"] = Kind.ReportPartialRead,
            ["security/security.orphaned_users"] = Kind.ReportPartialRead,
            ["security/security.clr_enabled_modules"] = Kind.ReportPartialRead,
            ["security/security.public_role_permissions"] = Kind.ReportPartialRead,
            ["querystore/qs.db_status"] = Kind.NameIt,
            ["livedbhealth/dbh.iqp_configs"] = Kind.NameIt,
            ["liveindexes/liveindexes.high_impact_missing"] = Kind.SwallowNoRaise,
            ["livedbhealth/dbh.high_vlf_count"] = Kind.ReportPartialRead,
            ["livedbhealth/dbh.vlf_detail"] = Kind.ReportPartialRead,
        };

        private readonly ITestOutputHelper _out;
        public PerDatabasePanelIsolationCensusTests(ITestOutputHelper output) => _out = output;

        // ── The syntax-tree walk ─────────────────────────────────────────────────────────────────────────────

        /// <summary>What the walk found in one batch. The last six fields are C5's and C6's: the fail counters found,
        /// whether the result SELECT uses the one counter, its stat-card form, its grid form, HAS_DBACCESS cursors, and
        /// HAS_DBACCESS calls outside the cursor that are not the test of a raising IF in the TRY inside the WHILE (R-c).</summary>
        internal sealed record Shape(
            int SysDatabases, int CursorsOverSysDatabases, int SysDatabasesOutsideCursorAndLoop, int AssigningSelectsOverSysDatabases,
            int Dynamic, int DynamicOutsideTryInLoop, int BracketLiterals, bool GuardedRaiseAfterLoop,
            int FailCounters, bool ResultUsesFailCounter, bool StatCardNotReadColumn, bool GridNoteRow, int HasDbAccessCursors,
            int HasDbAccessUnguarded)
        {
            public bool Member => SysDatabases > 0 && Dynamic > 0;
        }

        private static bool IsSysDatabases(NamedTableReference node)
        {
            var o = node.SchemaObject;
            return o?.BaseIdentifier != null && o.SchemaIdentifier != null && o.ServerIdentifier == null
                && string.Equals(o.BaseIdentifier.Value, "databases", StringComparison.OrdinalIgnoreCase)
                && string.Equals(o.SchemaIdentifier.Value, "sys", StringComparison.OrdinalIgnoreCase)
                && (o.DatabaseIdentifier == null || string.Equals(o.DatabaseIdentifier.Value, "master", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsDynamic(ExecuteSpecification node)
        {
            switch (node.ExecutableEntity)
            {
                case ExecutableStringList:
                    return true;
                case ExecutableProcedureReference p:
                    if (p.ProcedureReference?.ProcedureVariable != null) return true;
                    return string.Equals(p.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql",
                        StringComparison.OrdinalIgnoreCase);
                default:
                    return false;
            }
        }

        private sealed class SysDatabasesCounter : TSqlFragmentVisitor
        {
            public int Count;
            public override void ExplicitVisit(NamedTableReference node)
            {
                if (IsSysDatabases(node)) Count++;
                base.ExplicitVisit(node);
            }
        }

        private sealed class ShapeVisitor : TSqlFragmentVisitor
        {
            public int SysDatabases, CursorsOverSysDatabases, OutsideCursorAndLoop, AssigningSelects, Dynamic, DynamicOutsideTryInLoop, BracketLiterals;
            public int HasDbAccessCursors;
            /// <summary>C6 (R-c): HAS_DBACCESS calls outside the cursor over sys.databases that are not in the test of an IF
            /// whose THEN raises, inside the TRY block of a TRY...CATCH inside a WHILE.</summary>
            public int HasDbAccessUnguarded;
            /// <summary>C5 (a): every variable incremented by one inside a CATCH block of a TRY...CATCH inside a WHILE.</summary>
            public readonly HashSet<string> FailCounters = new(StringComparer.OrdinalIgnoreCase);
            private int _loop, _tryInLoop, _catchInLoop, _cursor, _cursorRefs, _cursorDbAccess, _raisingIfTest;

            public override void ExplicitVisit(NamedTableReference node)
            {
                if (IsSysDatabases(node))
                {
                    SysDatabases++;
                    if (_cursor > 0) _cursorRefs++;
                    else if (_loop == 0) OutsideCursorAndLoop++;
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(WhileStatement node)
            {
                _loop++;
                base.ExplicitVisit(node);
                _loop--;
            }

            public override void ExplicitVisit(DeclareCursorStatement node)
            {
                var before = _cursorRefs;
                var dbAccessBefore = _cursorDbAccess;
                _cursor++;
                base.ExplicitVisit(node);
                _cursor--;
                if (_cursorRefs > before)
                {
                    CursorsOverSysDatabases++;
                    if (_cursorDbAccess > dbAccessBefore) HasDbAccessCursors++;
                }
                // R-c: a cursor that does not read sys.databases is outside THE cursor, and its SELECT is no raising IF's test.
                else HasDbAccessUnguarded += _cursorDbAccess - dbAccessBefore;
            }

            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "HAS_DBACCESS", StringComparison.OrdinalIgnoreCase))
                {
                    if (_cursor > 0) _cursorDbAccess++;
                    else if (_raisingIfTest == 0) HasDbAccessUnguarded++;
                }
                base.ExplicitVisit(node);
            }

            // C6 (R-c): outside the cursor, HAS_DBACCESS may only be the test of an IF whose THEN raises, inside the TRY block
            // of a TRY...CATCH inside a WHILE, so the CATCH counts the database instead of the loop skipping it.
            public override void ExplicitVisit(IfStatement node)
            {
                var raising = _tryInLoop > 0 && ThenRaises(node.ThenStatement);
                if (raising) _raisingIfTest++;
                node.Predicate?.Accept(this);
                if (raising) _raisingIfTest--;
                node.ThenStatement?.Accept(this);
                node.ElseStatement?.Accept(this);
            }

            // Only the TRY block of a TRY...CATCH that sits inside a WHILE counts: an EXEC in the CATCH block is unprotected.
            public override void ExplicitVisit(TryCatchStatement node)
            {
                var inLoop = _loop > 0;
                if (inLoop) _tryInLoop++;
                node.TryStatements?.Accept(this);
                if (inLoop) _tryInLoop--;
                if (inLoop) _catchInLoop++;
                node.CatchStatements?.Accept(this);
                if (inLoop) _catchInLoop--;
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                if (_catchInLoop > 0 && node.Variable?.Name is { } name && IsIncrementByOne(node, name)) FailCounters.Add(name);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExecuteSpecification node)
            {
                if (IsDynamic(node))
                {
                    Dynamic++;
                    if (_tryInLoop == 0) DynamicOutsideTryInLoop++;
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(StringLiteral node)
            {
                var v = node.Value ?? "";
                if (v.EndsWith('[') || v.StartsWith(']')) BracketLiterals++;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(QuerySpecification node)
            {
                if (node.FromClause != null && node.SelectElements.Any(e => e is SelectSetVariable))
                {
                    var from = new SysDatabasesCounter();
                    node.FromClause.Accept(from);
                    if (from.Count > 0) AssigningSelects++;
                }
                base.ExplicitVisit(node);
            }
        }

        private static bool IsIntegerLiteral(ScalarExpression? e, string value) => e is IntegerLiteral { Value: var v } && v == value;
        private static bool IsVariable(ScalarExpression? e, string? name) =>
            name != null && e is VariableReference v && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase);

        /// <summary>SET @x += 1, or SET @x = @x + 1.</summary>
        private static bool IsIncrementByOne(SetVariableStatement s, string name) => s.AssignmentKind switch
        {
            AssignmentKind.AddEquals => IsIntegerLiteral(s.Expression, "1"),
            AssignmentKind.Equals => s.Expression is BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } b
                && IsVariable(b.FirstExpression, name) && IsIntegerLiteral(b.SecondExpression, "1"),
            _ => false,
        };

        private static bool IsVariableComparedToZero(BooleanExpression e) =>
            e is BooleanComparisonExpression { FirstExpression: VariableReference, SecondExpression: IntegerLiteral { Value: "0" } };

        /// <summary>C4's statement: IF &lt;variable&gt; ? 0 AND/OR &lt;variable&gt; ? 0 BEGIN ... RAISERROR or THROW ... RETURN ... END.</summary>
        private static bool IsGuardedRaise(IfStatement s)
        {
            if (s.Predicate is not BooleanBinaryExpression both || !IsVariableComparedToZero(both.FirstExpression)
                || !IsVariableComparedToZero(both.SecondExpression)) return false;
            if (s.ThenStatement is not BeginEndBlockStatement block) return false;
            var raised = false;
            foreach (var st in block.StatementList.Statements)
            {
                if (st is RaiseErrorStatement or ThrowStatement) raised = true;
                else if (st is ReturnStatement && raised) return true;
            }
            return false;
        }

        /// <summary>C6 (R-c): THEN is RAISERROR or THROW, or a BEGIN...END whose first statement is one.</summary>
        private static bool ThenRaises(TSqlStatement? then) => then switch
        {
            RaiseErrorStatement or ThrowStatement => true,
            BeginEndBlockStatement { StatementList: { Statements: { Count: > 0 } statements } } => statements[0] is RaiseErrorStatement or ThrowStatement,
            _ => false,
        };

        // ── C5's pieces ──────────────────────────────────────────────────────────────────────────────────────

        private sealed class SetVariableFinder : TSqlFragmentVisitor
        {
            public bool Found;
            public override void ExplicitVisit(SelectSetVariable node) { Found = true; base.ExplicitVisit(node); }
        }

        private sealed class VariableNames : TSqlFragmentVisitor
        {
            public readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
            public override void ExplicitVisit(VariableReference node) { Names.Add(node.Name); base.ExplicitVisit(node); }
        }

        /// <summary>Variables whose VALUE reaches the expression's result: a variable seen only in a CASE WHEN / IIF
        /// condition decides which text is shown and does not show the count (C5 (c), the grid's [Database] cell).</summary>
        private sealed class ValueVariables : TSqlFragmentVisitor
        {
            public readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);
            public override void ExplicitVisit(VariableReference node) { Names.Add(node.Name); base.ExplicitVisit(node); }
            public override void ExplicitVisit(SearchedWhenClause node) => node.ThenExpression?.Accept(this);
            public override void ExplicitVisit(SimpleCaseExpression node)
            {
                foreach (var w in node.WhenClauses) w.ThenExpression?.Accept(this);
                node.ElseExpression?.Accept(this);
            }
            public override void ExplicitVisit(IIfCall node)
            {
                node.ThenExpression?.Accept(this);
                node.ElseExpression?.Accept(this);
            }
        }

        private sealed class StringLiterals : TSqlFragmentVisitor
        {
            public readonly HashSet<string> Values = new(StringComparer.Ordinal);
            public override void ExplicitVisit(StringLiteral node) { Values.Add(node.Value ?? ""); base.ExplicitVisit(node); }
        }

        private static T Walk<T>(TSqlFragment f, T visitor) where T : TSqlFragmentVisitor { f.Accept(visitor); return visitor; }

        /// <summary>The fail counter, bare or in CAST / CONVERT (or parentheses).</summary>
        private static bool IsCounter(ScalarExpression? e, string counter) => e switch
        {
            VariableReference => IsVariable(e, counter),
            CastCall c => IsCounter(c.Parameter, counter),
            ConvertCall c => IsCounter(c.Parameter, counter),
            ParenthesisExpression p => IsCounter(p.Expression, counter),
            _ => false,
        };

        private static string? Alias(SelectScalarExpression e) => e.ColumnName?.Value;

        /// <summary>C5 (c), stat card: a column aliased [Not Read] that is the fail counter.</summary>
        private static bool HasNotReadColumn(SelectStatement result, string counter) =>
            result.QueryExpression is QuerySpecification q && q.SelectElements.OfType<SelectScalarExpression>()
                .Any(e => string.Equals(Alias(e), PartialReadText.ColumnName, StringComparison.Ordinal) && IsCounter(e.Expression, counter));

        /// <summary>A column reference whose last identifier is <paramref name="name"/> (ignore case).</summary>
        private static bool IsColumnNamed(ScalarExpression? e, string name) =>
            e is ColumnReferenceExpression { MultiPartIdentifier: { Identifiers: { Count: > 0 } ids } }
            && string.Equals(ids[ids.Count - 1].Value, name, StringComparison.OrdinalIgnoreCase);

        /// <summary>C5 (c) R-a, grid: the result's ORDER BY exists and its FIRST key is a column reference to the alias of the
        /// first branch's first select element, which is the integer literal 0 there and 1 in the second branch: the note
        /// row sorts first, so a MaxRows cut never drops it.</summary>
        private static bool SortsNoteRowFirst(QuerySpecification result, QuerySpecification firstBranch, QueryExpression? secondBranch)
        {
            while (secondBranch is QueryParenthesisExpression p) secondBranch = p.QueryExpression;
            if (result.OrderByClause?.OrderByElements is not { Count: > 0 } keys
                || firstBranch.SelectElements.FirstOrDefault() is not SelectScalarExpression noteKey
                || !IsIntegerLiteral(noteKey.Expression, "0") || Alias(noteKey) is not { } alias
                || secondBranch is not QuerySpecification rows
                || rows.SelectElements.FirstOrDefault() is not SelectScalarExpression rowKey
                || !IsIntegerLiteral(rowKey.Expression, "1")) return false;
            return IsColumnNamed(keys[0].Expression, alias);
        }

        /// <summary>C5 (c), grid: FROM (first branch UNION ALL ...) whose first branch puts the count and both suffixes in its
        /// [Database] cell and is gated by a WHERE that is fail counter &gt; 0 (or 0 &lt; fail counter). Any other comparison
        /// (= 0, &lt; 0, &gt;= 0, &lt;&gt; 0) shows the note when nothing failed or never shows it. The result sorts the note row
        /// first (R-a) and projects [Database] (R-b).</summary>
        private static bool HasGridNoteRow(SelectStatement result, string counter)
        {
            if (result.QueryExpression is not QuerySpecification q || q.FromClause?.TableReferences.Count != 1
                || q.FromClause.TableReferences[0] is not QueryDerivedTable derived) return false;
            QueryExpression? first = derived.QueryExpression;
            QueryExpression? second = null;
            var union = false;
            while (true)
            {
                if (first is QueryParenthesisExpression p) { first = p.QueryExpression; continue; }
                if (first is BinaryQueryExpression b)
                {
                    if (b.BinaryQueryExpressionType != BinaryQueryExpressionType.Union || !b.All) return false;
                    union = true;
                    first = b.FirstQueryExpression;
                    second = b.SecondQueryExpression;
                    continue;
                }
                break;
            }
            if (!union || first is not QuerySpecification branch) return false;

            var cell = branch.SelectElements.OfType<SelectScalarExpression>()
                .FirstOrDefault(e => string.Equals(Alias(e), "Database", StringComparison.OrdinalIgnoreCase));
            if (cell?.Expression is null) return false;
            if (!Walk(cell.Expression, new ValueVariables()).Names.Contains(counter)) return false;
            var literals = Walk(cell.Expression, new StringLiterals()).Values;
            if (!literals.Contains(PartialReadText.OneSuffix) || !literals.Contains(PartialReadText.ManySuffix)) return false;
            // R-a: the note row sorts first.
            if (!SortsNoteRowFirst(q, branch, second)) return false;
            // R-b: the result SELECT's own select list shows the [Database] column the note is in.
            if (!q.SelectElements.OfType<SelectScalarExpression>().Any(e => IsColumnNamed(e.Expression, "Database"))) return false;

            return branch.WhereClause?.SearchCondition is BooleanComparisonExpression w
                && ((w.ComparisonType == BooleanComparisonType.GreaterThan
                        && IsVariable(w.FirstExpression, counter) && IsIntegerLiteral(w.SecondExpression, "0"))
                    || (w.ComparisonType == BooleanComparisonType.LessThan
                        && IsVariable(w.SecondExpression, counter) && IsIntegerLiteral(w.FirstExpression, "0")));
        }

        internal static Shape Analyze(string site, string sql)
        {
            var script = AlertQueryCensusSource.Parse(sql, out var errors);
            Assert.True(script != null && errors.Count == 0,
                $"{site}: ScriptDom (TSql160Parser) could not parse this query ({AlertQueryCensusSource.DescribeParseErrors(errors)}). "
                + "A parse error is a failure, never a skip.");
            var v = new ShapeVisitor();
            script!.Accept(v);
            var guardedRaise = false;
            SelectStatement? result = null;
            foreach (var batch in script.Batches)
            {
                var afterLoop = false;
                foreach (var st in batch.Statements)
                {
                    if (st is WhileStatement) afterLoop = true;
                    else if (afterLoop && st is IfStatement i && IsGuardedRaise(i)) guardedRaise = true;
                    if (st is SelectStatement sel && !Walk(sel, new SetVariableFinder()).Found) result = sel;
                }
            }
            var counter = v.FailCounters.Count == 1 ? v.FailCounters.First() : null;
            var usesCounter = counter != null && result != null && Walk(result, new VariableNames()).Names.Contains(counter);
            return new Shape(v.SysDatabases, v.CursorsOverSysDatabases, v.OutsideCursorAndLoop, v.AssigningSelects,
                v.Dynamic, v.DynamicOutsideTryInLoop, v.BracketLiterals, guardedRaise,
                v.FailCounters.Count, usesCounter,
                usesCounter && HasNotReadColumn(result!, counter!),
                usesCounter && HasGridNoteRow(result!, counter!),
                v.HasDbAccessCursors, v.HasDbAccessUnguarded);
        }

        /// <summary>C5 for one ReportPartialRead member: null when it holds, else the one line that says why not.</summary>
        private static string? C5(Shape s, string panelType)
        {
            if (s.FailCounters != 1)
                return $"C5: {s.FailCounters} variable(s) incremented by one in a CATCH inside the WHILE (want exactly 1, the fail counter): "
                    + "the panel has no single count of the databases it could not read (I-3).";
            if (!s.ResultUsesFailCounter)
                return "C5: the result SELECT (the last top-level SELECT that assigns no variable) does not use the fail counter: "
                    + "a database the panel could not read vanishes from what it shows (I-3).";
            return panelType switch
            {
                "StatCard" => s.StatCardNotReadColumn ? null
                    : $"C5: the stat card's result SELECT has no column [{PartialReadText.ColumnName}] that is the fail counter (I-3).",
                "DataGrid" => s.GridNoteRow ? null
                    : "C5: the grid's result SELECT does not read FROM (first branch UNION ALL ...) whose first branch puts the fail "
                    + $"counter and the literals '{PartialReadText.OneSuffix}' and '{PartialReadText.ManySuffix}' in its [Database] cell "
                    + "under a WHERE that is the counter > 0, sorted first (ORDER BY the 0/1 branch key first) and with [Database] in "
                    + "the result's select list: the note row is missing, wrong, cut or hidden (I-3).",
                _ => $"C5: panel type '{panelType}' has no place to say how many databases were not read; use StatCard or DataGrid (I-3).",
            };
        }

        /// <summary>The rules a member of <paramref name="kind"/> breaks; each line starts with its rule id (C1..C6).</summary>
        internal static List<string> Violations(Kind kind, Shape s, string panelType)
        {
            var v = new List<string>();
            if (kind == Kind.SwallowNoRaise)
            {
                if (s.AssigningSelectsOverSysDatabases > 0)
                    v.Add($"C1: {s.AssigningSelectsOverSysDatabases} variable-assigning SELECT(s) read FROM sys.databases: that builds one statement for all databases.");
            }
            else if (s.CursorsOverSysDatabases != 1 || s.SysDatabasesOutsideCursorAndLoop != 0)
                v.Add($"C1: {s.CursorsOverSysDatabases} DECLARE CURSOR(s) over sys.databases (want exactly 1) and {s.SysDatabasesOutsideCursorAndLoop} "
                    + "other sys.databases reference(s) outside the WHILE (want 0): walk the databases one at a time.");
            if (s.DynamicOutsideTryInLoop > 0)
                v.Add($"C2: {s.DynamicOutsideTryInLoop} of {s.Dynamic} dynamic EXEC(s) are not inside the TRY block of a TRY...CATCH inside a WHILE: "
                    + "one database's error fails the whole panel.");
            if (s.BracketLiterals > 0)
                v.Add($"C3: {s.BracketLiterals} string literal(s) end with [ or start with ]: a database name goes into dynamic text through QUOTENAME only.");
            if (kind == Kind.ReportPartialRead && !s.GuardedRaiseAfterLoop)
                v.Add("C4: no IF (two variables compared to 0) after the WHILE whose block holds RAISERROR or THROW and then RETURN: "
                    + "a panel that could read no database must raise the last error, not show an empty result.");
            if (kind == Kind.ReportPartialRead && C5(s, panelType) is { } c5)
                v.Add(c5);
            // One C6 line however many of its two shapes the member has.
            if (kind == Kind.ReportPartialRead && (s.HasDbAccessCursors > 0 || s.HasDbAccessUnguarded > 0))
                v.Add("C6:"
                    + (s.HasDbAccessCursors > 0 ? " the cursor pre-filters with HAS_DBACCESS." : "")
                    + (s.HasDbAccessUnguarded > 0 ? $" {s.HasDbAccessUnguarded} HAS_DBACCESS call(s) outside the cursor are not the test of an IF "
                        + "whose THEN raises (RAISERROR or THROW) inside the TRY of a TRY...CATCH inside the WHILE." : "")
                    + " A database the login cannot open is dropped without being counted (I-3).");
            return v;
        }

        private static string RuleIds(IEnumerable<string> violations) => string.Join(",", violations.Select(x => x.Substring(0, 2)));

        // ── Enumeration from the config tree ─────────────────────────────────────────────────────────────────

        internal sealed record Site(string Key, string Field, string Sql, string PanelType);

        internal static List<Site> Sites()
        {
            var sites = new List<Site>();
            foreach (var d in OwnQueryCostCensusTests.LoadShippedDashboards().Dashboards ?? new List<DashboardDefinition>())
                foreach (var p in d.AllPanels())
                {
                    if (p is null) continue;
                    var key = $"{d.Id}/{p.Id}";
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServer)) sites.Add(new Site(key, "sqlServer", p.Query!.SqlServer!, p.PanelType));
                    if (!string.IsNullOrWhiteSpace(p.Query?.SqlServerLegacy)) sites.Add(new Site(key, "sqlServerLegacy", p.Query!.SqlServerLegacy!, p.PanelType));
                }
            return sites;
        }

        private static List<(Site Site, Shape Shape)> Members() =>
            Sites().Select(s => (Site: s, Shape: Analyze($"{s.Key} ({s.Field})", s.Sql))).Where(x => x.Shape.Member).ToList();

        [Fact]
        public void Every_panel_that_runs_dynamic_text_over_sys_databases_is_registered_and_every_registration_is_such_a_panel()
        {
            var sites = Sites();
            Assert.True(sites.Count >= 200, $"HARNESS: only {sites.Count} panel queries enumerated, so this census would pass nearly vacuously");
            var members = Members();
            _out.WriteLine($"{sites.Count} panel query text(s), {members.Count} member(s): "
                + string.Join(", ", members.Select(m => $"{m.Site.Key} ({m.Site.Field})")));

            var memberKeys = members.Select(m => m.Site.Key).ToHashSet(StringComparer.Ordinal);
            var unregistered = memberKeys.Where(k => !Reviewed.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var stale = Reviewed.Keys.Where(k => !memberKeys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.True(unregistered.Count == 0 && stale.Count == 0,
                "PerDatabasePanelIsolationCensusTests.Reviewed is not 1:1 with the panels that run dynamic text over sys.databases.\n"
                + $"  Not registered ({unregistered.Count}): {string.Join(", ", unregistered)}\n"
                + "    Write the panel on the skeleton (one cursor over sys.databases with no HAS_DBACCESS; SET @sql with QUOTENAME(@db); "
                + "INSERT @r EXEC sys.sp_executesql inside TRY inside the WHILE, SET @fail += 1 in the CATCH; the guarded RAISERROR after it; "
                + "the fail count in the result) and register it by kind.\n"
                + $"  Registered, no longer such a panel ({stale.Count}): {string.Join(", ", stale)}\n    Remove the stale row.");
        }

        [Fact]
        public void Every_registered_panel_keeps_one_database_from_failing_the_whole_panel()
        {
            var members = Members();
            Assert.True(members.Count > 0, "HARNESS: no member was enumerated, so no rule was judged");
            var bad = new List<string>();
            foreach (var (site, shape) in members)
            {
                if (!Reviewed.TryGetValue(site.Key, out var kind)) continue;   // the registration test names it
                var v = Violations(kind, shape, site.PanelType);
                _out.WriteLine($"{site.Key} ({site.Field}) [{kind}, {site.PanelType}]: {(v.Count == 0 ? "ok" : RuleIds(v))}");
                bad.AddRange(v.Select(x => $"{site.Key} ({site.Field}) [{kind}, {site.PanelType}] {x}"));
            }
            Assert.True(bad.Count == 0,
                $"{bad.Count} rule(s) broken (invariants I-1, I-2 and I-3 in this file's header):\n" + string.Join("\n", bad));
        }

        // ── The proof that the rules bite (no shipped panel is read here) ───────────────────────────────────────────

        private static string Sha256Hex(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        /// <summary>The one superseded entry under <paramref name="key"/> whose query.sqlServer has this SHA-256, with the
        /// panelType it shipped with.</summary>
        private static (string Sql, string PanelType) SupersededBody(string key, string sha256, string shippedAt)
        {
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Config", "dashboard-config.superseded.json");
            var entries = JsonNode.Parse(File.ReadAllText(path))!["supersededPanels"]!.AsArray();
            var hits = entries
                .Where(e => $"{(string?)e!["dashboardId"]}/{(string?)e["panelId"]}" == key)
                .Select(e => (Sql: (string?)e!["panel"]?["query"]?["sqlServer"] ?? "", PanelType: (string?)e["panel"]?["panelType"] ?? ""))
                .Where(x => Sha256Hex(x.Sql) == sha256)
                // Distinct: two superseded entries may carry the same body and differ only in other fields (dbh.vlf_detail
                // has one from a column-colour change and one from a3a3a6f4); each is a real shipped panel the migrator re-bases.
                .Distinct().ToList();
            Assert.True(hits.Count == 1,
                $"{key}: {hits.Count} distinct (body, panelType) pairs carry the body dev {shippedAt} shipped (sha256 {sha256}); want exactly 1");
            return hits[0];
        }

        /// <summary>The nine bodies dev fd6785f0 shipped, by the SHA-256 of their query.sqlServer text (UTF-8), with the kind
        /// each panel has now and the rules that body breaks. The text itself is read from the superseded file.</summary>
        public static TheoryData<string, string, string, string> BodiesShippedBefore() => new()
        {
            { "querystore/qs.state_alert", "013c85e0fa333ea50ec19f7a08c72cd54b3a490a94388c0dbe8390bdcd30856b", nameof(Kind.ReportPartialRead), "C1,C2,C4,C5" },
            { "querystore/qs.forced_plans", "b2a2bf240e0a12eabe43f5c061862272dd3e310f389e4ca59987680d251e0f37", nameof(Kind.ReportPartialRead), "C1,C2,C3,C4,C5" },
            { "querystore/qs.db_status", "5374df04b8506c09547e464ef7a05763aa72d92f9b56fa485568f3457cd09f40", nameof(Kind.NameIt), "C1,C2" },
            { "querystore/qs.forced_plans_list", "c0a149bccd911370f47da11a01adcad9c4ccab68967e5814850d443305207af7", nameof(Kind.ReportPartialRead), "C1,C2,C3,C4,C5" },
            { "querystore/qs.regressed_queries", "76cea7751e1300a583565f0f28a4f749d354afb44947a28c0f3606aba0e0d259", nameof(Kind.ReportPartialRead), "C1,C2,C3,C4,C5" },
            { "livedbhealth/dbh.iqp_configs", "33de3039d2c075e072cfa40810b613d50f95b2d60addda5cc20604a80461c398", nameof(Kind.NameIt), "C1,C2" },
            // The three security panels already walked a cursor (C1 holds); their EXEC had no TRY, nothing raised, nothing
            // was counted, and the cursor pre-filtered with HAS_DBACCESS.
            { "security/security.orphaned_users", "b923ce4b25ef91fd52534548e49acee1c16ddab11c29e7fd1994206205dc5324", nameof(Kind.ReportPartialRead), "C2,C4,C5,C6" },
            { "security/security.clr_enabled_modules", "1dc4d0ac1aba93023387a829904d497c77310a1df9cb9a7a4a95d599457b6a33", nameof(Kind.ReportPartialRead), "C2,C4,C5,C6" },
            { "security/security.public_role_permissions", "100310ac354af296e8a3035c4644e8123bac8084e65b3657e0a1f887c67ec2cd", nameof(Kind.ReportPartialRead), "C2,C4,C5,C6" },
        };

        [Theory]
        [MemberData(nameof(BodiesShippedBefore))]
        public void The_body_each_changed_panel_shipped_before_goes_red(string key, string sha256, string kindName, string expectedRules)
        {
            var (sql, panelType) = SupersededBody(key, sha256, "fd6785f0");
            var shape = Analyze(key + " (superseded)", sql);
            Assert.True(shape.Member, $"{key}: the body shipped before is not a member, so the enumerator would not have seen it");
            var kind = Enum.Parse<Kind>(kindName);
            Assert.Equal(kind, Reviewed[key]);
            Assert.Equal(expectedRules, RuleIds(Violations(kind, shape, panelType)));
        }

        /// <summary>The nine bodies dev a3a3a6f4 shipped (before I-3), by SHA-256, with the rules each breaks as a
        /// ReportPartialRead member: the seven walked databases safely and counted failures but showed no count (C5); the three
        /// security ones also pre-filtered with HAS_DBACCESS (C6); the two VLF panels swallowed a failure in an empty CATCH
        /// and never raised (C4, C5).</summary>
        public static TheoryData<string, string, string> BodiesShippedAtA3a3a6f4() => new()
        {
            { "querystore/qs.state_alert", "94f3615d2ad37bbead2a8de24c88282ea415297c101ccbcfb0fe68a66565085b", "C5" },
            { "querystore/qs.forced_plans", "08c254fc09986f32031ad9f91d08b5e3af82214a8de4b0d02fa090dc90af3655", "C5" },
            { "querystore/qs.forced_plans_list", "c750b0780bf5cbc4274efc1e8c24e1e11a2bdd1412974f457adc027c88a605a5", "C5" },
            { "querystore/qs.regressed_queries", "ee0477dddc619ef4cd470b1c3a65c38dc2cda457dd0ddb2d91b92a491afa588b", "C5" },
            { "security/security.orphaned_users", "0ea7d62e7dae78e130744317ad2c52d5f6de425625141cbfe9e734334210a176", "C5,C6" },
            { "security/security.clr_enabled_modules", "6601ecd2f666dc559f5f211a19dc7f54a329b333e0c0e842996069b448fa37a0", "C5,C6" },
            { "security/security.public_role_permissions", "eb0aba4e1b8f3ce912e830963e543a3692859ca300ea460cf18a3254357173c3", "C5,C6" },
            { "livedbhealth/dbh.high_vlf_count", "6a2c5baecddb105637ad6ab9c8bc17fd9f4f0bec36d6be76903af8f84284456c", "C4,C5" },
            { "livedbhealth/dbh.vlf_detail", "b6fd90e2117d2b6c0226552f72712304a168ad2b93ea7e5cf48f489ae7dd7847", "C4,C5" },
        };

        [Theory]
        [MemberData(nameof(BodiesShippedAtA3a3a6f4))]
        public void The_body_each_panel_shipped_at_a3a3a6f4_goes_red_on_C5(string key, string sha256, string expectedRules)
        {
            var (sql, panelType) = SupersededBody(key, sha256, "a3a3a6f4");
            var shape = Analyze(key + " (superseded a3a3a6f4)", sql);
            Assert.True(shape.Member, $"{key}: the a3a3a6f4 body is not a member, so the enumerator would not have seen it");
            Assert.Equal(Kind.ReportPartialRead, Reviewed[key]);
            Assert.Equal(expectedRules, RuleIds(Violations(Kind.ReportPartialRead, shape, panelType)));
        }

        /// <summary>One synthetic stat-card panel on the skeleton. Clean as ReportPartialRead (and so as NameIt and SwallowNoRaise).</summary>
        internal const string Skeleton =
            "SET NOCOUNT ON; DECLARE @r TABLE (db NVARCHAR(128), n INT); "
            + "DECLARE @db SYSNAME, @sql NVARCHAR(MAX), @ok INT = 0, @fail INT = 0, @err NVARCHAR(2048); "
            + "DECLARE pdb CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR SELECT name FROM sys.databases WHERE database_id > 4 AND state_desc = N'ONLINE'; "
            + "OPEN pdb; FETCH NEXT FROM pdb INTO @db; "
            + "WHILE @@FETCH_STATUS = 0 BEGIN BEGIN TRY "
            + "SET @sql = N'SELECT @db, COUNT(*) FROM ' + QUOTENAME(@db) + N'.sys.objects'; "
            + "INSERT @r EXEC sys.sp_executesql @sql, N'@db SYSNAME', @db; SET @ok += 1; END TRY "
            + "BEGIN CATCH SET @fail += 1; SET @err = ERROR_MESSAGE(); END CATCH; FETCH NEXT FROM pdb INTO @db; END; CLOSE pdb; DEALLOCATE pdb; "
            + "IF @ok = 0 AND @fail > 0 BEGIN RAISERROR(N'No database could be read. Last error: %s', 16, 1, @err); RETURN; END; "
            + "SELECT COUNT(*) AS [Value], @fail AS [Not Read] FROM @r;";

        private const string StatResult = "SELECT COUNT(*) AS [Value], @fail AS [Not Read] FROM @r;";

        /// <summary>The grid twin: the note row first when @fail &gt; 0, then the rows.</summary>
        internal static readonly string SkeletonGrid = Mutate(Skeleton, StatResult,
            "SELECT [Database], [n] FROM (SELECT 0 AS [_o], CAST(@fail AS NVARCHAR(12)) + CASE WHEN @fail = 1 THEN N' database not read' "
            + "ELSE N' databases not read' END AS [Database], NULL AS [n] WHERE @fail > 0 UNION ALL SELECT 1, db, n FROM @r) AS x "
            + "ORDER BY [_o], [Database];");

        private static string Mutate(string text, string find, string replace)
        {
            var at = text.IndexOf(find, StringComparison.Ordinal);
            Assert.True(at >= 0 && text.IndexOf(find, at + 1, StringComparison.Ordinal) < 0,
                $"HARNESS: the specimen anchor does not occur exactly once: {find}");
            return text.Replace(find, replace, StringComparison.Ordinal);
        }

        private const string Catch = "BEGIN CATCH SET @fail += 1; SET @err = ERROR_MESSAGE(); END CATCH;";
        private const string Raise = "IF @ok = 0 AND @fail > 0 BEGIN RAISERROR(N'No database could be read. Last error: %s', 16, 1, @err); RETURN; END; ";

        internal static string Specimen(string name) => name switch
        {
            "skeleton" => Skeleton,
            "skeleton-grid" => SkeletonGrid,
            // C2: the EXEC with no TRY round it (and C5: no CATCH, so nothing counts a failed database).
            "try-removed" => Mutate(Mutate(Skeleton, "BEGIN BEGIN TRY ", "BEGIN "), " END TRY " + Catch, ""),
            // C2 (and C4, whose IF must follow a top-level WHILE): ONE TRY round the whole loop, so the first error ends the loop.
            "try-round-the-loop" => Mutate(Mutate(Skeleton, "WHILE @@FETCH_STATUS = 0 BEGIN BEGIN TRY ", "BEGIN TRY WHILE @@FETCH_STATUS = 0 BEGIN "),
                "END TRY " + Catch + " FETCH NEXT FROM pdb INTO @db; END;", "FETCH NEXT FROM pdb INTO @db; END; END TRY " + Catch),
            // C2: the EXEC moved into the CATCH block.
            "exec-in-catch" => Mutate(Mutate(Skeleton, "INSERT @r EXEC sys.sp_executesql @sql, N'@db SYSNAME', @db; SET @ok += 1; END TRY", "SET @ok += 1; END TRY"),
                "SET @err = ERROR_MESSAGE(); END CATCH;", "SET @err = ERROR_MESSAGE(); INSERT @r EXEC sys.sp_executesql @sql, N'@db SYSNAME', @db; END CATCH;"),
            // C3: the name pasted between brackets.
            "bracket-concat" => Mutate(Skeleton, "' + QUOTENAME(@db) + N'", "[' + @db + N']"),
            // C3: only the closing half is a literal (no literal ends with [).
            "bracket-close-only" => Mutate(Skeleton, "' + QUOTENAME(@db) + N'", "' + NCHAR(91) + @db + N']"),
            // C3: only the opening half is a literal (no literal starts with ]).
            "bracket-open-only" => Mutate(Skeleton, "' + QUOTENAME(@db) + N'", "[' + @db + NCHAR(93) + N'"),
            // C2, and a member at all: the only EXEC runs a procedure variable, with no TRY round it.
            "exec-procedure-variable" => Mutate(Mutate(Specimen("try-removed"), "@sql NVARCHAR(MAX), @ok INT = 0", "@sql NVARCHAR(MAX), @p NVARCHAR(300) = N'sys.sp_executesql', @ok INT = 0"),
                "INSERT @r EXEC sys.sp_executesql @sql, N'@db SYSNAME', @db;", "INSERT @r EXEC @p @sql, N'@db SYSNAME', @db;"),
            // C1: a second cursor over sys.databases.
            "two-cursors" => Mutate(Skeleton, "OPEN pdb; ",
                "DECLARE pdb2 CURSOR LOCAL STATIC FORWARD_ONLY READ_ONLY FOR SELECT name FROM sys.databases WHERE database_id <= 4; OPEN pdb; "),
            // C4: nothing raises.
            "raise-removed" => Mutate(Skeleton, Raise, ""),
            // C4: the IF is there and compares constants, not the two counters.
            "raise-guarded-by-constants" => Mutate(Skeleton, "IF @ok = 0 AND @fail > 0 BEGIN RAISERROR", "IF 1 = 1 AND 2 = 2 BEGIN RAISERROR"),
            // C4: raises and carries on to the final SELECT.
            "raise-without-return" => Mutate(Skeleton, " RETURN; END; ", " END; "),
            // C4: the raise is there and nothing guards it.
            "raise-unguarded" => Mutate(Skeleton, "IF @ok = 0 AND @fail > 0 BEGIN RAISERROR", "BEGIN RAISERROR"),
            // C1: a second read of sys.databases outside the loop (the fail count stays in the result).
            "second-read-outside-the-loop" => Mutate(Skeleton, StatResult,
                "SELECT COUNT(*) AS [Value], @fail AS [Not Read] FROM @r r JOIN sys.databases d ON d.name = r.db;"),
            // C1: the pre-lane shape, and its two modern spellings.
            "concat-union-all" => "DECLARE @sql NVARCHAR(MAX) = N''; SELECT @sql = @sql + N'SELECT ' + QUOTENAME(name, '''') + N' AS db, COUNT(*) AS n FROM ' "
                + "+ QUOTENAME(name) + N'.sys.objects UNION ALL ' FROM sys.databases WHERE database_id > 4; "
                + "SET @sql = LEFT(@sql, LEN(@sql) - 10); EXEC sys.sp_executesql @sql;",
            "string-agg" => "DECLARE @sql NVARCHAR(MAX); SELECT @sql = STRING_AGG(CAST(N'SELECT ' + QUOTENAME(name, '''') + N' AS db, COUNT(*) AS n FROM ' "
                + "+ QUOTENAME(name) + N'.sys.objects' AS NVARCHAR(MAX)), N' UNION ALL ') FROM sys.databases WHERE database_id > 4; "
                + "EXEC sys.sp_executesql @sql;",
            "concat-function" => "DECLARE @sql NVARCHAR(MAX) = N''; SELECT @sql = CONCAT(@sql, N'SELECT ', QUOTENAME(name, ''''), N' AS db, COUNT(*) AS n FROM ', "
                + "QUOTENAME(name), N'.sys.objects UNION ALL ') FROM sys.databases WHERE database_id > 4; "
                + "SET @sql = LEFT(@sql, LEN(@sql) - 10); EXEC(@sql);",
            // C5 (b): the stat card no longer returns the fail count.
            "not-read-dropped" => Mutate(Skeleton, ", @fail AS [Not Read] FROM @r;", " FROM @r;"),
            // C5 (b): the [Not Read] column carries the count of databases READ.
            "not-read-is-ok-counter" => Mutate(Skeleton, "@fail AS [Not Read]", "@ok AS [Not Read]"),
            // C5 (c): the grid's plural literal is not PartialReadText.ManySuffix.
            "grid-note-literal-changed" => Mutate(SkeletonGrid, "N' databases not read'", "N' databases unread'"),
            // C5 (a): two variables count failures, so there is no single count to show.
            "two-fail-counters" => Mutate(Mutate(Skeleton, "@fail INT = 0,", "@fail INT = 0, @fail2 INT = 0,"),
                "BEGIN CATCH SET @fail += 1;", "BEGIN CATCH SET @fail += 1; SET @fail2 += 1;"),
            // C5 (a): the counter counts every database, not the ones whose read failed.
            "fail-counted-outside-catch" => Mutate(Skeleton, Catch, "BEGIN CATCH SET @err = ERROR_MESSAGE(); END CATCH; SET @fail += 1;"),
            // C5 (c): the note prints a constant 1 (the counter only picks the plural in the CASE condition).
            "grid-note-without-count" => Mutate(SkeletonGrid, "CAST(@fail AS NVARCHAR(12))", "N'1'"),
            // C5 (c): the note sits in another column; [Database] is NULL.
            "grid-note-not-in-database-column" => Mutate(SkeletonGrid, "END AS [Database], NULL AS [n] WHERE", "END AS [n], NULL AS [Database] WHERE"),
            // C5 (c): the note row is gated the wrong way: '0 databases not read' when all is read, nothing when one fails.
            "grid-note-gate-inverted" => Mutate(SkeletonGrid, "WHERE @fail > 0", "WHERE @fail = 0"),
            // C5 (c): the note row's gate can never be true, so the note never shows.
            "grid-note-gate-never" => Mutate(SkeletonGrid, "WHERE @fail > 0", "WHERE @fail < 0"),
            // Clean: the same gate written with the zero first.
            "grid-note-gate-zero-first" => Mutate(SkeletonGrid, "WHERE @fail > 0", "WHERE 0 < @fail"),
            // C6: the cursor drops the databases the login cannot open.
            "has-dbaccess-prefilter" => Mutate(Skeleton, "state_desc = N'ONLINE'; ", "state_desc = N'ONLINE' AND HAS_DBACCESS(name) = 1; "),
            // C5 (c) R-a: the outer ORDER BY drops the [_o] key, so the note row (NULLs) can sort last and a MaxRows cut drops it.
            "grid-order-drops-sort-key" => Mutate(SkeletonGrid, "ORDER BY [_o], [Database];", "ORDER BY [Database];"),
            // C5 (c) R-b: the outer select list does not project [Database], so the note is never shown.
            "grid-database-not-projected" => Mutate(SkeletonGrid, "SELECT [Database], [n] FROM (", "SELECT [n] FROM ("),
            // Clean (R-c control, the VLF shape): HAS_DBACCESS tested by an IF that raises, first in the TRY inside the WHILE.
            "has-dbaccess-raise-in-try" => Mutate(Skeleton, "BEGIN BEGIN TRY ", "BEGIN BEGIN TRY IF HAS_DBACCESS(@db) = 0 RAISERROR(N'x', 16, 1); "),
            // C6 R-c: HAS_DBACCESS outside the cursor skips the database before the TRY, so nothing counts it.
            "has-dbaccess-skip-in-loop" => Mutate(Skeleton, "BEGIN BEGIN TRY ",
                "BEGIN IF HAS_DBACCESS(@db) = 0 BEGIN FETCH NEXT FROM pdb INTO @db; CONTINUE; END; BEGIN TRY "),
            // Not a member: sys.databases only inside a string (the dbh.security_overview shape).
            "sys-databases-inside-a-string" => "DECLARE @sql NVARCHAR(MAX) = N'SELECT COUNT(*) AS n FROM sys.databases WHERE is_trustworthy_on = 1'; EXEC sys.sp_executesql @sql;",
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such specimen"),
        };

        [Theory]
        [InlineData("skeleton", nameof(Kind.ReportPartialRead), "StatCard", "")]
        [InlineData("skeleton", nameof(Kind.NameIt), "StatCard", "")]
        [InlineData("skeleton", nameof(Kind.SwallowNoRaise), "StatCard", "")]
        [InlineData("skeleton-grid", nameof(Kind.ReportPartialRead), "DataGrid", "")]
        [InlineData("try-removed", nameof(Kind.ReportPartialRead), "StatCard", "C2,C5")]
        [InlineData("try-removed", nameof(Kind.NameIt), "StatCard", "C2")]
        [InlineData("try-removed", nameof(Kind.SwallowNoRaise), "StatCard", "C2")]
        [InlineData("try-round-the-loop", nameof(Kind.ReportPartialRead), "StatCard", "C2,C4,C5")]
        [InlineData("exec-in-catch", nameof(Kind.ReportPartialRead), "StatCard", "C2")]
        [InlineData("bracket-concat", nameof(Kind.ReportPartialRead), "StatCard", "C3")]
        [InlineData("bracket-concat", nameof(Kind.NameIt), "StatCard", "C3")]
        [InlineData("bracket-concat", nameof(Kind.SwallowNoRaise), "StatCard", "C3")]
        [InlineData("bracket-close-only", nameof(Kind.ReportPartialRead), "StatCard", "C3")]
        [InlineData("bracket-open-only", nameof(Kind.ReportPartialRead), "StatCard", "C3")]
        [InlineData("exec-procedure-variable", nameof(Kind.ReportPartialRead), "StatCard", "C2,C5")]
        [InlineData("two-cursors", nameof(Kind.ReportPartialRead), "StatCard", "C1")]
        [InlineData("two-cursors", nameof(Kind.NameIt), "StatCard", "C1")]
        [InlineData("raise-removed", nameof(Kind.ReportPartialRead), "StatCard", "C4")]
        [InlineData("raise-removed", nameof(Kind.NameIt), "StatCard", "")]
        [InlineData("raise-guarded-by-constants", nameof(Kind.ReportPartialRead), "StatCard", "C4")]
        [InlineData("raise-without-return", nameof(Kind.ReportPartialRead), "StatCard", "C4")]
        [InlineData("raise-unguarded", nameof(Kind.ReportPartialRead), "StatCard", "C4")]
        [InlineData("second-read-outside-the-loop", nameof(Kind.ReportPartialRead), "StatCard", "C1")]
        [InlineData("second-read-outside-the-loop", nameof(Kind.NameIt), "StatCard", "C1")]
        [InlineData("second-read-outside-the-loop", nameof(Kind.SwallowNoRaise), "StatCard", "")]
        [InlineData("concat-union-all", nameof(Kind.ReportPartialRead), "StatCard", "C1,C2,C4,C5")]
        [InlineData("concat-union-all", nameof(Kind.SwallowNoRaise), "StatCard", "C1,C2")]
        [InlineData("string-agg", nameof(Kind.ReportPartialRead), "StatCard", "C1,C2,C4,C5")]
        [InlineData("string-agg", nameof(Kind.SwallowNoRaise), "StatCard", "C1,C2")]
        [InlineData("concat-function", nameof(Kind.ReportPartialRead), "StatCard", "C1,C2,C4,C5")]
        [InlineData("concat-function", nameof(Kind.SwallowNoRaise), "StatCard", "C1,C2")]
        [InlineData("not-read-dropped", nameof(Kind.ReportPartialRead), "StatCard", "C5")]
        [InlineData("not-read-is-ok-counter", nameof(Kind.ReportPartialRead), "StatCard", "C5")]
        [InlineData("grid-note-literal-changed", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("two-fail-counters", nameof(Kind.ReportPartialRead), "StatCard", "C5")]
        [InlineData("fail-counted-outside-catch", nameof(Kind.ReportPartialRead), "StatCard", "C5")]
        [InlineData("grid-note-without-count", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("grid-note-not-in-database-column", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("grid-note-gate-inverted", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("grid-note-gate-never", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("grid-note-gate-zero-first", nameof(Kind.ReportPartialRead), "DataGrid", "")]
        [InlineData("has-dbaccess-prefilter", nameof(Kind.ReportPartialRead), "StatCard", "C6")]
        [InlineData("grid-order-drops-sort-key", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("grid-database-not-projected", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("has-dbaccess-raise-in-try", nameof(Kind.ReportPartialRead), "StatCard", "")]
        [InlineData("has-dbaccess-skip-in-loop", nameof(Kind.ReportPartialRead), "StatCard", "C6")]
        // C5 (c): a stat card's result on a grid panel, a grid's result on a stat card, and a panel type with no place to say it.
        [InlineData("skeleton", nameof(Kind.ReportPartialRead), "DataGrid", "C5")]
        [InlineData("skeleton-grid", nameof(Kind.ReportPartialRead), "StatCard", "C5")]
        [InlineData("skeleton", nameof(Kind.ReportPartialRead), "HorizontalBar", "C5")]
        public void A_specimen_goes_red_on_exactly_its_rules(string specimen, string kindName, string panelType, string expectedRules)
        {
            var shape = Analyze("specimen " + specimen, Specimen(specimen));
            Assert.True(shape.Member, $"specimen {specimen} is not a member, so the enumerator would not see a panel written this way");
            Assert.Equal(expectedRules, RuleIds(Violations(Enum.Parse<Kind>(kindName), shape, panelType)));
        }

        [Fact]
        public void A_batch_that_names_sys_databases_only_inside_a_string_is_not_a_member()
        {
            var shape = Analyze("specimen sys-databases-inside-a-string", Specimen("sys-databases-inside-a-string"));
            Assert.Equal(1, shape.Dynamic);
            Assert.Equal(0, shape.SysDatabases);
            Assert.False(shape.Member);
        }
    }
}
