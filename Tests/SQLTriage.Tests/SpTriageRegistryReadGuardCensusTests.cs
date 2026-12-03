/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant (lane sp-triage-lowpriv-output, 2026-11-06): a run of sp_triage by a login that is not sysadmin sends the
    /// client no error and returns its report. A registry read (<c>xp_regread</c>, <c>xp_instance_regread</c>) that the
    /// login may not run is NOT a catchable error: inside TRY it still flags its statement and System.Data.SqlClient
    /// throws (PROVED on NEW2022, build windows 141 and 143, both with System.Data.SqlClient; sqlcmd over ODBC completed the
    /// same run). Microsoft.Data.SqlClient, the app's client, throws too: PROVED on NEW2022 (SQL Server 2022 16.0.4305.5,
    /// build window 151), where SpTriageLowPrivilegeRunLiveTests went red on mutant M1 with SqlException 22001 for all six
    /// logins. On OLD2017 (2017 14.0.2140.2) window 151 PROVED the System.Data.SqlClient throw on the same mutant (app-shape
    /// run L-M1), and build window 153 PROVED the Microsoft.Data.SqlClient throw there too: the same class went red on M1
    /// with SqlException 22001 for every low-privilege login. So every registry read sits in the ThenStatement of an IF
    /// whose predicate is <c>@CanReadRegistry = 1</c> (or an AND chain holding it), and the script writes that flag ONCE,
    /// from <c>IS_SRVROLEMEMBER(N'sysadmin')</c>. These rows read scripts/SQLDBA.ORG.sp_triage.sql; the runtime proof (each
    /// low-privilege rig login runs the script and the client sees no exception) is SpTriageLowPrivilegeRunLiveTests.
    /// </summary>
    public class SpTriageRegistryReadGuardCensusTests
    {
        private const string Flag = "@CanReadRegistry";

        internal static readonly Regex RegistryProcName = new(@"^(xp_reg|xp_instance_reg)", RegexOptions.IgnoreCase);
        internal static readonly Regex RegistryNameInText = new(@"xp_reg|xp_instance_reg", RegexOptions.IgnoreCase);

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        private static RegistryReadVisitor Walk(string text, out int parseErrors)
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(text, out parseErrors);
            var v = new RegistryReadVisitor();
            foreach (var t in trees) t.Accept(v);
            return v;
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): every <c>ExecutableProcedureReference</c> (an EXEC statement and INSERT ... EXEC alike)
        /// whose procedure base name starts xp_reg or xp_instance_reg lies in the ThenStatement of an IF whose predicate is
        /// <c>@CanReadRegistry = 1</c>, alone or inside an AND chain, at any depth above it. An ELSE branch, an OR, a NOT or
        /// <c>= 0</c> does not count. The site count is pinned from the tree: 7 at 2026-11-06 (the domain read, CPU name,
        /// CPU MHz, ActivePowerScheme, PreferredPlan, and the two SQL-below-2012 service-account reads); 9 from 2026-11-19
        /// (lane bundle-agent-job-history-limiter-checks: the two SQL Agent reads of the job history limiter block,
        /// JobHistoryMaxRows and JobHistoryMaxRowsPerJob).
        /// </summary>
        [Fact]
        public void Every_registry_read_sits_in_the_then_branch_of_the_sysadmin_gate()
        {
            var v = Walk(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a call");

            var all = string.Join("; ", v.Sites.Select(s => $"{s.Name}@{s.Line}{(s.Guarded ? "" : " UNGUARDED")}"));
            v.Sites.Should().HaveCount(9, "at 2026-11-19 sp_triage has nine registry reads; a new one must be read and "
                + "guarded, a removed one must leave this pin. Sites: " + all);
            v.Sites.Where(s => !s.Guarded).Should().BeEmpty(
                "a registry read outside IF @CanReadRegistry = 1 makes a low-privilege run end in a client error. Sites: " + all);
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): the gate itself is pinned. @CanReadRegistry is declared once and written exactly once
        /// (DECLARE with a value, SET, SELECT @v = ..., UPDATE ... SET @v = ..., FETCH INTO and EXEC ... OUTPUT all count);
        /// that write is a SET whose expression calls <c>IS_SRVROLEMEMBER(N'sysadmin')</c>, and it comes before the first
        /// registry read. Without this a second SET, or one that does not test the role, opens every guarded read.
        /// </summary>
        [Fact]
        public void The_gate_is_written_once_from_the_sysadmin_role_test_before_the_first_read()
        {
            var v = Walk(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a write");

            var all = string.Join("; ", v.Writes.Select(w => $"{w.How}@{w.Line}"));
            v.Declares.Should().Be(1, $"{Flag} is declared once. Writes: " + all);
            v.Writes.Should().ContainSingle($"exactly one write may set {Flag}. Writes: " + all);
            var w0 = v.Writes[0];
            w0.How.Should().Be("set", "Writes: " + all);
            w0.TestsSysadmin.Should().BeTrue($"the one write of {Flag} must call IS_SRVROLEMEMBER(N'sysadmin'). Writes: " + all);
            v.Sites.Should().NotBeEmpty();
            w0.Line.Should().BeLessThan(v.Sites.Min(s => s.Line), "the flag is set before the first registry read");
        }

        /// <summary>
        /// ⚠ TRIPWIRE on CHARACTERS, not a structural guarantee: every <c>StringLiteral</c> node in the tree, and the joined
        /// literal pieces of each concatenation and EXEC string list, is matched for xp_reg / xp_instance_reg
        /// (case-insensitive). Allow-list: none. A registry read run as dynamic SQL is invisible to the structural census
        /// above, which is why the domain read became a direct EXEC. It cannot see a name assembled across statements or
        /// from a variable; the structural census and the live run are the guarantees.
        /// </summary>
        [Fact]
        public void No_string_literal_names_a_registry_procedure()
        {
            var trees = SpTriageHostCommandCensusTests.ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a tripwire over a tree with parse errors can miss a literal");
            var v = new LiteralVisitor();
            foreach (var t in trees) t.Accept(v);
            v.Literals.Count.Should().BeGreaterThan(100, "the tripwire must actually see the script's literals");

            v.Literals.Where(l => RegistryNameInText.IsMatch(l.Value))
                .Select(l => $"line {l.StartLine}: {Trunc(l.Value)}")
                .Should().BeEmpty("a literal naming a registry procedure is a registry read (or text about one) the structural census cannot see");
            v.Chains.Where(c => RegistryNameInText.IsMatch(string.Concat(c.Pieces)))
                .Select(c => $"line {c.Line}: {Trunc(string.Concat(c.Pieces))}")
                .Should().BeEmpty("pieces of one concatenation or EXEC string list that together name a registry procedure");
        }

        /// <summary>The visitor's own rows, on fixtures in the shapes the script uses (EXEC with named or positional
        /// parameters, INSERT ... EXEC, a nested IF inside the guarded branch).</summary>
        [Theory]
        [InlineData("IF @CanReadRegistry = 1 EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", true)]
        [InlineData("IF @CanReadRegistry = 1 BEGIN IF LEN(@v) < 5 BEGIN EXEC master..xp_regread @rootkey = N'a', @key = N'b', @value_name = N'c', @value = @v OUTPUT; END END", true)]
        [InlineData("IF @IsSQLAzure = 0 AND @CanReadRegistry = 1 EXECUTE xp_instance_regread N'a', N'b', N'c', @v OUTPUT;", true)]
        [InlineData("IF (@CanReadRegistry = 1) INSERT @t EXEC master.dbo.xp_regread N'a', N'b', N'c';", true)]
        [InlineData("EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        [InlineData("IF @CanReadRegistry = 1 SET @v = 1; ELSE EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        [InlineData("IF @CanReadRegistry = 0 EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        [InlineData("IF @CanReadRegistry = 1 OR @x = 1 EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        [InlineData("IF NOT (@CanReadRegistry = 1) EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        [InlineData("IF @HostProbesAllowed = 1 EXEC xp_regread N'a', N'b', N'c', @v OUTPUT;", false)]
        public void The_visitor_tells_a_guarded_read_from_an_unguarded_one(string sql, bool guarded)
        {
            var v = Walk(sql, out var parseErrors);
            parseErrors.Should().Be(0);
            v.Sites.Should().ContainSingle().Which.Guarded.Should().Be(guarded);
        }

        private static string Trunc(string s) => (s.Length > 90 ? s[..90] + "..." : s).Replace("\r", " ").Replace("\n", " ");

        internal sealed record Site(string Name, int Line, bool Guarded);
        internal sealed record FlagWrite(string How, int Line, bool TestsSysadmin);

        /// <summary>Walks IFs by hand so the THEN branch of the gate is told apart from its ELSE (the shape of
        /// SpTriageHostCommandCensusTests.HostCallVisitor).</summary>
        internal sealed class RegistryReadVisitor : TSqlFragmentVisitor
        {
            private int _guard;
            public readonly List<Site> Sites = new();
            public readonly List<FlagWrite> Writes = new();
            public int Declares;

            /// <summary><c>@CanReadRegistry = 1</c>, in parentheses or as one operand of an AND chain; nothing else.</summary>
            internal static bool IsGuard(BooleanExpression? p)
            {
                while (p is BooleanParenthesisExpression pe) p = pe.Expression;
                if (p is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and)
                    return IsGuard(and.FirstExpression) || IsGuard(and.SecondExpression);
                return p is BooleanComparisonExpression b
                    && b.ComparisonType == BooleanComparisonType.Equals
                    && b.FirstExpression is VariableReference vr && IsFlag(vr)
                    && b.SecondExpression is IntegerLiteral il && il.Value == "1";
            }

            private static bool IsFlag(VariableReference? v) =>
                v is not null && string.Equals(v.Name, Flag, StringComparison.OrdinalIgnoreCase);

            public override void ExplicitVisit(IfStatement node)
            {
                node.Predicate?.Accept(this);
                var guarded = IsGuard(node.Predicate);
                if (guarded) _guard++;
                node.ThenStatement?.Accept(this);
                if (guarded) _guard--;
                node.ElseStatement?.Accept(this);
            }

            public override void ExplicitVisit(ExecutableProcedureReference node)
            {
                if (node.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is string n && RegistryProcName.IsMatch(n))
                    Sites.Add(new Site(n, node.StartLine, _guard > 0));
                base.ExplicitVisit(node);
            }

            private void Write(string how, TSqlFragment at, ScalarExpression? value) =>
                Writes.Add(new FlagWrite(how, at.StartLine, value is not null && CallsSysadminTest(value)));

            private static bool CallsSysadminTest(TSqlFragment f)
            {
                var finder = new SysadminCallFinder();
                f.Accept(finder);
                return finder.Found;
            }

            public override void ExplicitVisit(SetVariableStatement node)
            {
                if (IsFlag(node.Variable)) Write("set", node, node.AssignmentKind == AssignmentKind.Equals ? node.Expression : null);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DeclareVariableElement node)
            {
                if (string.Equals(node.VariableName?.Value, Flag, StringComparison.OrdinalIgnoreCase))
                {
                    Declares++;
                    if (node.Value is not null) Write("declare", node, node.Value);
                }
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectSetVariable node)
            {
                if (IsFlag(node.Variable)) Write("select", node, node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AssignmentSetClause node)
            {
                if (IsFlag(node.Variable)) Write("update-set", node, node.NewValue);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExecuteParameter node)
            {
                if (node.IsOutput && node.ParameterValue is VariableReference pv && IsFlag(pv)) Write("output", node, null);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FetchCursorStatement node)
            {
                foreach (var into in node.IntoVariables)
                    if (IsFlag(into)) Write("fetch-into", node, null);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>A call <c>IS_SRVROLEMEMBER('sysadmin')</c> (one argument, the role name as a literal).</summary>
        private sealed class SysadminCallFinder : TSqlFragmentVisitor
        {
            public bool Found;
            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "IS_SRVROLEMEMBER", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.Count == 1
                    && node.Parameters[0] is StringLiteral s && string.Equals(s.Value, "sysadmin", StringComparison.OrdinalIgnoreCase))
                    Found = true;
                base.ExplicitVisit(node);
            }
        }

        internal sealed record Chain(int Line, List<string> Pieces);

        /// <summary>Every literal, plus the literal pieces of each outermost + chain and EXEC string list (the same walk as
        /// SpTriageHostCommandCensusTests.LiteralVisitor, which is private to that class).</summary>
        private sealed class LiteralVisitor : TSqlFragmentVisitor
        {
            private int _depth;
            public readonly List<StringLiteral> Literals = new();
            public readonly List<Chain> Chains = new();

            public override void ExplicitVisit(StringLiteral node) { Literals.Add(node); base.ExplicitVisit(node); }

            public override void ExplicitVisit(BinaryExpression node)
            {
                if (_depth == 0 && node.BinaryExpressionType == BinaryExpressionType.Add)
                {
                    var pieces = new List<string>();
                    Flatten(node, pieces);
                    if (pieces.Count > 1) Chains.Add(new Chain(node.StartLine, pieces));
                }
                _depth++;
                base.ExplicitVisit(node);
                _depth--;
            }

            public override void ExplicitVisit(ExecutableStringList node)
            {
                var pieces = node.Strings.OfType<StringLiteral>().Select(s => s.Value).ToList();
                if (pieces.Count > 1) Chains.Add(new Chain(node.StartLine, pieces));
                base.ExplicitVisit(node);
            }

            private static void Flatten(ScalarExpression e, List<string> acc)
            {
                switch (e)
                {
                    case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } b: Flatten(b.FirstExpression, acc); Flatten(b.SecondExpression, acc); break;
                    case ParenthesisExpression p: Flatten(p.Expression, acc); break;
                    case StringLiteral s: acc.Add(s.Value); break;
                }
            }
        }
    }
}
