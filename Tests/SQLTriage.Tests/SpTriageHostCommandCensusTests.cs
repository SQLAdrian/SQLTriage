/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Invariant 1 (lane sp-triage-no-shell-skip, 2026-10-16): with default parameters no code path in sp_triage runs a
    /// host command (xp_cmdshell, sp_OA*, sp_execute_external_script, a job step through sp_add_jobstep/sp_start_job),
    /// even on a server where xp_cmdshell is ALREADY on. Every such call sits in the THEN branch of an IF whose
    /// predicate is exactly <c>@HostProbesAllowed = 1</c>, the one gate the script computes from
    /// <c>@EnableXpCmdShell = 1 AND @StateOfXP_CMDSHELL = 1</c>. These rows read scripts/SQLDBA.ORG.sp_triage.sql;
    /// the runtime proof (an XE session sees zero xp_cmdshell statements on a default run) is the lane's live L1.
    /// </summary>
    public class SpTriageHostCommandCensusTests
    {
        internal static readonly Regex HostProcName =
            new(@"^(xp_cmdshell|sp_OA\w*|sp_execute_external_script|sp_add_jobstep|sp_start_job)$", RegexOptions.IgnoreCase);

        private static string Script() =>
            File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));

        internal static List<TSqlFragment> ParseBatches(string text, out int parseErrors)
        {
            var trees = new List<TSqlFragment>();
            parseErrors = 0;
            foreach (var b in SqlGoBatchSplitter.Split(text).Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(b), out var errors);
                parseErrors += errors.Count;
                if (tree is not null) trees.Add(tree);
            }
            return trees;
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): every <c>ExecuteSpecification</c> (EXEC statement AND INSERT ... EXEC) naming a host
        /// procedure is inside the ThenStatement of <c>IF @HostProbesAllowed = 1</c>. An ELSE branch, an
        /// <c>IF @HostProbesAllowed = 0</c>, or a test of <c>@StateOfXP_CMDSHELL</c> does not count.
        /// </summary>
        [Fact]
        public void Every_host_command_sits_in_the_then_branch_of_the_opt_in_gate()
        {
            var trees = ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a call");
            var v = new HostCallVisitor();
            foreach (var t in trees) t.Accept(v);

            v.Sites.Should().HaveCount(1, "at 2026-10-16 sp_triage has exactly ONE host-command site, the SPN probe "
                + "(INSERT ... EXEC xp_cmdshell @spnCheckCmd); the dead syscounters PowerShell call was deleted. A new site "
                + "must be looked at, not absorbed. Sites: " + string.Join("; ", v.Sites.Select(s => $"{s.Name}@{s.Line}")));
            v.Sites.Where(s => !s.Gated).Should().BeEmpty(
                "every host command must sit in the THEN branch of IF @HostProbesAllowed = 1 (default parameters run none)");
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): the host-command census above only sees a host procedure NAMED in the tree. Dynamic
        /// EXEC forms hide the name, so each is counted from the tree: an <c>ExecutableStringList</c> (EXEC('...') /
        /// EXEC(@sql)) or an EXEC whose procedure is a VARIABLE (EXEC @p ...). Variable-procedure EXECs are never
        /// allowed. String-list EXECs that are not in the THEN branch of the gate are PINNED by shape (see
        /// <see cref="PinnedStringListExecs"/>): a new one is looked at, not absorbed. The shape is read from the tree,
        /// not from a line number. EXEC sp_executesql @dynamicSQL (about 65 sites, a plain procedure call whose text is
        /// built by concatenation) is NOT walked: the literal tripwire below is its cover.
        /// </summary>
        [Fact]
        public void Dynamic_exec_forms_are_pinned_and_none_runs_a_procedure_held_in_a_variable()
        {
            var trees = ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a call");
            var v = new HostCallVisitor();
            foreach (var t in trees) t.Accept(v);

            var viaVariable = v.Dynamic.Where(d => d.Kind.StartsWith("variable-procedure")).ToList();
            viaVariable.Should().BeEmpty("EXEC @proc hides which procedure runs; the census cannot tell it from a host command. "
                + "Sites: " + string.Join("; ", viaVariable.Select(d => $"{d.Kind}@{d.Line}")));

            var ungated = v.Dynamic.Where(d => !d.Gated).GroupBy(d => d.Kind).ToDictionary(g => g.Key, g => g.Count());
            ungated.OrderBy(k => k.Key, StringComparer.Ordinal).Should().Equal(PinnedStringListExecs.OrderBy(k => k.Key, StringComparer.Ordinal),
                "the dynamic EXEC forms outside the gate are pinned by shape at 2026-10-16; a new one (or a changed shape) "
                + "is a host command the structural census cannot see until someone reads it. Found: "
                + string.Join("; ", v.Dynamic.Where(d => !d.Gated).Select(d => $"{d.Kind}@{d.Line}")));
        }

        /// <summary>
        /// Pinned at 2026-10-16 from the tree (5 sites: 2 literal, 2 EXEC (@query), 1 concatenation): none of them runs a host command and none sits under the
        /// gate. The SPN probe is not in this list: it is a procedure call (xp_cmdshell), not a string EXEC.
        /// </summary>
        internal static readonly Dictionary<string, int> PinnedStringListExecs = new()
        {
            // the stub EXEC ('CREATE PROCEDURE ...') at the top of the script and the stpSecurity read-back EXEC ('SELECT ...')
            ["literal"] = 2,
            // the VLF count: INSERT ... EXEC (@query), once per DBCC LOGINFO shape
            ["variable @query"] = 2,
            // the multi-domain read-back, which splices @ThisDomain into the text
            ["concatenation"] = 1,
        };

        /// <summary>
        /// Literal text that NAMES a host procedure without running it, and how many literals carry exactly that text at
        /// 2026-10-16 (14 literals, 8 distinct texts). Each is a message, a step name, or a name passed to sp_configure
        /// (the opt-in enable/restore of xp_cmdshell, itself behind @EnableXpCmdShell) or compared to
        /// sys.configurations. A NEW literal naming a host procedure, or a new copy of one of these texts, is red.
        /// </summary>
        internal static readonly Dictionary<string, int> LiteralsThatOnlyNameAHostProcedure = new()
        {
            // sp_configure 'xp_cmdshell', 1|0, the sys.configurations name filter and a settings-table value
            ["xp_cmdshell"] = 5,
            // RAISERROR messages and skip-row step / reason text of the opt-in enable and restore
            ["xp_cmdshell was OFF; enabled for this run only. xp_cmdshell and show advanced options will be restored to their state before this run at the end."] = 1,
            ["Enable xp_cmdshell for this run"] = 1,
            ["Could not enable xp_cmdshell (insufficient rights or Azure); host-probe sections will be skipped."] = 1,
            ["xp_cmdshell disabled and @EnableXpCmdShell=0; host-probe sections (SPN) will be skipped."] = 1,
            ["skipped: xp_cmdshell could not be enabled"] = 1,
            ["xp_cmdshell and show advanced options restored to their state before this run."] = 2,
            ["WARNING: could not restore xp_cmdshell to OFF - please disable it manually."] = 2,
        };

        internal static readonly Regex HostNameInText =
            new(@"xp_cmdshell|sp_OA[A-Za-z]|sp_execute_external_script|sp_add_jobstep|sp_start_job", RegexOptions.IgnoreCase);

        /// <summary>
        /// ⚠ TRIPWIRE on CHARACTERS, not a structural guarantee: every <c>StringLiteral</c> node in the tree is matched for
        /// a host procedure NAME, with no EXEC keyword required (so <c>DECLARE @p = N'xp_cmdshell'</c>,
        /// <c>EXEC sp_executesql N'EXEC xp_cmdshell ...'</c> and <c>EXEC('xp_cmdshell ...')</c> all hit). Literals that
        /// only name xp_cmdshell are allow-listed by exact text with a pinned count. Literals of one concatenation (and
        /// the pieces of an EXEC string list) are also joined and re-matched, so an EXEC split across two literals hits.
        /// It cannot see a name assembled across statements or from a variable; the structural census above, the
        /// dynamic-EXEC pins and the live XE run are the guarantees.
        /// </summary>
        [Fact]
        public void No_string_literal_names_a_host_procedure_beyond_the_allow_list()
        {
            var trees = ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a literal");
            var v = new LiteralVisitor();
            foreach (var t in trees) t.Accept(v);
            v.Literals.Count.Should().BeGreaterThan(100, "the tripwire must actually see the script's literals");

            var named = v.Literals.Where(l => HostNameInText.IsMatch(l.Value)).ToList();
            var unexpected = named.Where(l => !LiteralsThatOnlyNameAHostProcedure.ContainsKey(l.Value))
                .Select(l => $"line {l.StartLine}: {Trunc(l.Value)}").ToList();
            unexpected.Should().BeEmpty("a literal that names a host procedure and is not on the allow-list is a host command "
                + "(or the start of one) the structural census cannot see");

            var counts = named.GroupBy(l => l.Value).ToDictionary(g => g.Key, g => g.Count());
            counts.OrderBy(k => k.Key, StringComparer.Ordinal).Should().Equal(
                LiteralsThatOnlyNameAHostProcedure.OrderBy(k => k.Key, StringComparer.Ordinal),
                "each allow-listed text is pinned by count; a new copy of one is a new use that has to be read");

            var joined = v.Chains.Where(c => HostNameInText.IsMatch(
                    string.Concat(c.Pieces.Where(x => !LiteralsThatOnlyNameAHostProcedure.ContainsKey(x)))))
                .Select(c => $"line {c.Line}: {Trunc(string.Concat(c.Pieces))}").ToList();
            joined.Should().BeEmpty("pieces of one concatenation or EXEC string list that together name a host procedure");
        }

        private static string Trunc(string s) => (s.Length > 90 ? s[..90] + "..." : s).Replace("\r", " ").Replace("\n", " ");

        /// <summary>
        /// STRUCTURE (ScriptDom): the gate itself is pinned. @HostProbesAllowed is declared once, initialised to 0 (or
        /// not at all). Exactly ONE other write sets it to anything but the literal 0 (SET, SELECT @v = ..., UPDATE ...
        /// SET @v = ..., FETCH INTO and EXEC ... OUTPUT are all counted); that write is a <c>SET @HostProbesAllowed = 1</c>
        /// in the THEN branch of an IF whose predicate is <c>@EnableXpCmdShell = 1 AND @StateOfXP_CMDSHELL = 1</c>.
        /// Without this a second, unconditional SET opens every gated block.
        /// </summary>
        [Fact]
        public void Only_one_write_opens_the_gate_and_it_sits_under_the_opt_in_predicate()
        {
            var trees = ParseBatches(Script(), out var parseErrors);
            parseErrors.Should().Be(0, "a census over a tree with parse errors can miss a write");
            var v = new HostCallVisitor();
            foreach (var t in trees) t.Accept(v);

            var all = string.Join("; ", v.GateWrites.Select(w => $"{w.How}={w.Value}@{w.Line}{(w.UnderOptInPredicate ? " (under opt-in)" : "")}"));
            var declares = v.GateWrites.Where(w => w.How == "declare").ToList();
            declares.Should().ContainSingle("@HostProbesAllowed is declared once. Writes: " + all);
            declares[0].Value.Should().BeOneOf(new[] { "0", "<none>" }, "the gate starts closed. Writes: " + all);

            var opens = v.GateWrites.Where(w => w.How != "declare" && w.Value != "0").ToList();
            opens.Should().ContainSingle("exactly one write other than the DECLARE and literal-0 resets may touch the gate. Writes: " + all);
            opens[0].How.Should().Be("set", "Writes: " + all);
            opens[0].Value.Should().Be("1", "Writes: " + all);
            opens[0].UnderOptInPredicate.Should().BeTrue(
                "the one write that opens the gate must sit in the THEN branch of IF @EnableXpCmdShell = 1 AND @StateOfXP_CMDSHELL = 1. Writes: " + all);
        }

        /// <summary>
        /// STRUCTURE (ScriptDom) + a C# model of the same class: the SPN probe accepts the service account only through
        /// <c>@DBEngineLogin COLLATE Latin1_General_BIN2 NOT LIKE '%[^-A-Za-z0-9 .\_$@]%'</c> with a non-empty value whose
        /// first character is not a hyphen. The tree must carry that exact LIKE (so the model below is the script's own
        /// class); the rows then pin which real account shapes pass and which shell metacharacters do not. The same rows
        /// were run against the T-SQL predicate on .\OLD2017 by the lane builder (evidence, not this test).
        /// </summary>
        [Fact]
        public void The_service_account_allow_list_is_the_bin2_class_in_the_script()
        {
            var trees = ParseBatches(Script(), out _);
            var v = new LikeVisitor();
            foreach (var t in trees) t.Accept(v);
            v.Matches.Should().ContainSingle("the SPN probe's allow-list is ONE NOT LIKE on @DBEngineLogin under Latin1_General_BIN2");
        }

        [Theory]
        [InlineData(@"NT Service\MSSQL$INST", true)]
        [InlineData(@"NT Service\MSSQL$OLD2017", true)]
        [InlineData(@"NT AUTHORITY\NETWORK SERVICE", true)]
        [InlineData(@"CORP\gmsa$", true)]
        [InlineData(@"CORP\svc-sql", true)]
        [InlineData("svc@corp", true)]
        [InlineData("LocalSystem", true)]
        [InlineData("a]b", false)]
        [InlineData("a^b", false)]
        [InlineData("a%b", false)]
        [InlineData("a&b", false)]
        [InlineData("a|b", false)]
        [InlineData("a\"b", false)]
        [InlineData("a'b", false)]
        [InlineData("café", false)]
        [InlineData("-D x", false)]
        [InlineData("", false)]
        [InlineData("   ", false)]
        [InlineData(null, false)]
        public void The_allow_list_accepts_real_accounts_and_refuses_shell_metacharacters(string? account, bool accepted)
        {
            AllowListModel(account).Should().Be(accepted);
        }

        /// <summary>The script's predicate, modelled: NOT NULL, LEN() > 0 (LEN ignores trailing spaces), first char not '-',
        /// and every char in the BIN2 class [-A-Za-z0-9 .\_$@] (ASCII code points only).</summary>
        internal static bool AllowListModel(string? s)
        {
            if (s is null) return false;
            if (s.TrimEnd(' ').Length == 0) return false;
            if (s[0] == '-') return false;
            return s.All(c => c == '-' || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == ' ' || c == '.' || c == '\\' || c == '_' || c == '$' || c == '@');
        }

        // BEGIN-CENSUS-VISITORS (a scratch harness lifts this region; keep it free of xunit/FluentAssertions)
        internal sealed record Site(string Name, int Line, bool Gated);
        internal sealed record DynSite(string Kind, int Line, bool Gated);
        internal sealed record GateWrite(string How, int Line, string Value, bool UnderOptInPredicate);

        /// <summary>Walks IFs by hand so the THEN branch of <c>IF @HostProbesAllowed = 1</c> is told apart from its ELSE.</summary>
        internal sealed class HostCallVisitor : TSqlFragmentVisitor
        {
            private int _gate;
            private readonly List<BooleanExpression> _thenPredicates = new();
            public readonly List<Site> Sites = new();
            public readonly List<DynSite> Dynamic = new();
            public readonly List<GateWrite> GateWrites = new();

            internal static bool IsGatePredicate(BooleanExpression? p) =>
                p is BooleanComparisonExpression b
                && b.ComparisonType == BooleanComparisonType.Equals
                && b.FirstExpression is VariableReference vr
                && string.Equals(vr.Name, "@HostProbesAllowed", StringComparison.OrdinalIgnoreCase)
                && b.SecondExpression is IntegerLiteral il && il.Value == "1";

            /// <summary>The variable name when <paramref name="e"/> is <c>@v = 1</c> (parentheses allowed), else null.</summary>
            private static string? VarEqualsOne(BooleanExpression? e)
            {
                while (e is BooleanParenthesisExpression pe) e = pe.Expression;
                return e is BooleanComparisonExpression b
                    && b.ComparisonType == BooleanComparisonType.Equals
                    && b.FirstExpression is VariableReference vr
                    && b.SecondExpression is IntegerLiteral il && il.Value == "1"
                    ? vr.Name.ToLowerInvariant() : null;
            }

            /// <summary><c>@EnableXpCmdShell = 1 AND @StateOfXP_CMDSHELL = 1</c>, either order, nothing else.</summary>
            internal static bool IsOptInPredicate(BooleanExpression? p)
            {
                while (p is BooleanParenthesisExpression pe) p = pe.Expression;
                if (p is not BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and) return false;
                var names = new[] { VarEqualsOne(and.FirstExpression), VarEqualsOne(and.SecondExpression) };
                return names.All(n => n is not null)
                    && names.OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(new[] { "@enablexpcmdshell", "@stateofxp_cmdshell" });
            }

            public override void ExplicitVisit(IfStatement node)
            {
                node.Predicate?.Accept(this);
                var gated = IsGatePredicate(node.Predicate);
                if (gated) _gate++;
                if (node.Predicate is not null) _thenPredicates.Add(node.Predicate);
                node.ThenStatement?.Accept(this);
                if (node.Predicate is not null) _thenPredicates.RemoveAt(_thenPredicates.Count - 1);
                if (gated) _gate--;
                node.ElseStatement?.Accept(this);
            }

            public override void ExplicitVisit(ExecuteSpecification node)
            {
                switch (node.ExecutableEntity)
                {
                    case ExecutableProcedureReference r:
                        if (r.ProcedureReference?.ProcedureVariable is VariableReference pv)
                            Dynamic.Add(new DynSite("variable-procedure " + pv.Name.ToLowerInvariant(), node.StartLine, _gate > 0));
                        else if (r.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is string n && HostProcName.IsMatch(n))
                            Sites.Add(new Site(n, node.StartLine, _gate > 0));
                        break;
                    case ExecutableStringList l:
                        Dynamic.Add(new DynSite(Shape(l), node.StartLine, _gate > 0));
                        break;
                }
                base.ExplicitVisit(node);
            }

            /// <summary>One string literal, one variable, or anything longer (a concatenation).</summary>
            private static string Shape(ExecutableStringList l) =>
                l.Strings.Count == 1 && l.Strings[0] is StringLiteral ? "literal"
                : l.Strings.Count == 1 && l.Strings[0] is VariableReference v ? "variable " + v.Name.ToLowerInvariant()
                : "concatenation";

            private static bool IsGateVar(VariableReference? v) =>
                v is not null && string.Equals(v.Name, "@HostProbesAllowed", StringComparison.OrdinalIgnoreCase);

            private static string Lit(ScalarExpression? e) => e switch { null => "<none>", IntegerLiteral il => il.Value, _ => "<expr>" };

            private void Write(string how, TSqlFragment at, ScalarExpression? value) =>
                GateWrites.Add(new GateWrite(how, at.StartLine, Lit(value), _thenPredicates.Any(IsOptInPredicate)));

            public override void ExplicitVisit(SetVariableStatement node)
            {
                if (IsGateVar(node.Variable))
                    Write("set", node, node.AssignmentKind == AssignmentKind.Equals ? node.Expression : new StringLiteral { Value = "compound" });
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(DeclareVariableElement node)
            {
                if (string.Equals(node.VariableName?.Value, "@HostProbesAllowed", StringComparison.OrdinalIgnoreCase))
                    Write("declare", node, node.Value);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(SelectSetVariable node)
            {
                if (IsGateVar(node.Variable)) Write("select", node, node.Expression);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(AssignmentSetClause node)
            {
                if (IsGateVar(node.Variable)) Write("update-set", node, node.NewValue);
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExecuteParameter node)
            {
                if (node.IsOutput && node.ParameterValue is VariableReference pv && IsGateVar(pv))
                    Write("output", node, new StringLiteral { Value = "output" });
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(FetchCursorStatement node)
            {
                foreach (var into in node.IntoVariables)
                    if (IsGateVar(into)) Write("fetch-into", node, new StringLiteral { Value = "fetch" });
                base.ExplicitVisit(node);
            }
        }

        internal sealed record Chain(int Line, List<string> Pieces);

        private sealed class LiteralVisitor : TSqlFragmentVisitor
        {
            private int _depth;
            public readonly List<StringLiteral> Literals = new();
            public readonly List<Chain> Chains = new();

            public override void ExplicitVisit(StringLiteral node) { Literals.Add(node); base.ExplicitVisit(node); }

            /// <summary>The string-literal pieces of one concatenation (outermost + chain only; variables contribute nothing).</summary>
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

            /// <summary>EXEC ('a' + @b + 'c') may arrive as a list of value expressions, not a BinaryExpression.</summary>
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
        // END-CENSUS-VISITORS

        private sealed class LikeVisitor : TSqlFragmentVisitor
        {
            public readonly List<LikePredicate> Matches = new();
            public override void ExplicitVisit(LikePredicate node)
            {
                if (node.NotDefined
                    && node.FirstExpression is VariableReference v
                    && string.Equals(v.Name, "@DBEngineLogin", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Collation?.Value, "Latin1_General_BIN2", StringComparison.OrdinalIgnoreCase)
                    && node.SecondExpression is StringLiteral s && s.Value == @"%[^-A-Za-z0-9 .\_$@]%")
                    Matches.Add(node);
                base.ExplicitVisit(node);
            }
        }
    }
}
