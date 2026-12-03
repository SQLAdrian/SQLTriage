/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Lane bundle-sp-triage-5 (2026-11-05), member M1. Invariant: every fix-text row sp_triage emits parses and runs on the
    /// instance it describes, for any schema and any name length. sp_triage builds that text inside dynamic SQL, so these
    /// rows read the executed texts the way <see cref="SpTriageDbNameQuotingCensusTests"/> does (InnerTexts: each executed
    /// variable's text rebuilt from its literal parts, non-literals as a placeholder identifier, parsed with TSql160Parser).
    /// (a), (b) and (d) are STRUCTURE over those trees. (e) is a TRIPWIRE on characters. None of them runs anything: the
    /// GUARANTEE is the lane's live step, which executes the emitted rows on an instance (lane
    /// sp-triage-section-18-index-suggestions, 2026-11-14: its shape runner runs every section-18 CREATE on a copy of its
    /// table). No shared helper in the script carries this: a function would break sp_triage_static_objects_are_the_procedure_only.
    /// </summary>
    public class SpTriageFixTextShapeCensusTests
    {
        private readonly ITestOutputHelper _out;
        public SpTriageFixTextShapeCensusTests(ITestOutputHelper output) => _out = output;

        /// <summary>The script's own trees ("outer") and the tree of every executed text that parses ("inner ...").</summary>
        private static List<(string Where, bool Inner, List<TSqlFragment> Nodes)> Levels()
        {
            var list = new List<(string, bool, List<TSqlFragment>)>();
            foreach (var nodes in SpTriageDbNameQuotingCensusTests.Trees())
            {
                list.Add(("outer", false, nodes));
                foreach (var (target, line, sql) in SpTriageDbNameQuotingCensusTests.InnerTexts(nodes))
                {
                    var tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
                    if (errors.Count > 0 || tree is null) continue;
                    var v = new SpTriageDbNameQuotingCensusTests.AllNodes();
                    tree.Accept(v);
                    list.Add(($"inner {target} (built at batch line {line})", true, v.Nodes));
                }
            }
            return list;
        }

        private static ScalarExpression Unwrap(ScalarExpression e)
        {
            while (e is ParenthesisExpression p) e = p.Expression;
            return e;
        }

        private static bool IsQuoteName(FunctionCall f) =>
            string.Equals(f.FunctionName.Value, "QUOTENAME", StringComparison.OrdinalIgnoreCase) && f.Parameters.Count >= 1;

        /// <summary>A + chain whose first operand is a string literal ('IX_SQLDBA_' + ...).</summary>
        private static bool IsLiteralLedChain(ScalarExpression e)
        {
            if (Unwrap(e) is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } chain) return false;
            var ops = new List<ScalarExpression>();
            SpTriageDbNameQuotingCensusTests.FlattenAdd(chain, ops);
            return ops.Count > 1 && Unwrap(ops[0]) is StringLiteral;
        }

        private static string Text(TSqlFragment f) =>
            string.Concat(Enumerable.Range(f.FirstTokenIndex, f.LastTokenIndex - f.FirstTokenIndex + 1).Select(k => f.ScriptTokenStream[k].Text));

        /// <summary>
        /// (a) STRUCTURE: an object name sp_triage BUILDS for fix text (a literal prefix + a column) is cut to 128 characters
        /// before QUOTENAME, because QUOTENAME returns NULL for input over 128 characters and NULL + text is NULL (the row's
        /// statement disappears). Every QUOTENAME whose argument is a + chain led by a string literal must take
        /// LEFT(&lt;chain&gt;, n) with n &lt;= 128 instead. Site: the FK index name. The missing-index name left this row on
        /// 2026-11-14 (lane sp-triage-section-18-index-suggestions): it is built from a cut readable part + a hash, not a
        /// literal-led chain, and row (d) guards it. The walk must find at least one.
        /// </summary>
        [Fact]
        public void Every_built_name_is_cut_to_128_characters_before_QUOTENAME()
        {
            var sites = new List<string>();
            var offenders = new List<string>();
            foreach (var (where, _, nodes) in Levels())
            {
                foreach (var q in nodes.OfType<FunctionCall>().Where(IsQuoteName))
                {
                    var arg = Unwrap(q.Parameters[0]);
                    if (arg is LeftFunctionCall left && left.Parameters.Count == 2 && IsLiteralLedChain(left.Parameters[0]))
                    {
                        sites.Add($"{where} line {q.StartLine}");
                        var bounded = Unwrap(left.Parameters[1]) is IntegerLiteral n && int.TryParse(n.Value, out var k) && k <= 128;
                        if (!bounded) offenders.Add($"{where} line {q.StartLine}: LEFT(<name>, {Text(left.Parameters[1])}) can pass more than 128 characters to QUOTENAME");
                    }
                    else if (IsLiteralLedChain(arg))
                    {
                        sites.Add($"{where} line {q.StartLine}");
                        offenders.Add($"{where} line {q.StartLine}: {Text(q)}");
                    }
                }
            }
            _out.WriteLine($"built-name QUOTENAME sites: {sites.Count}");
            foreach (var s in sites) _out.WriteLine("  " + s);
            sites.Count.Should().BeGreaterThanOrEqualTo(1, "the FK index name is built this way; finding none means the walk is blind");
            offenders.Should().BeEmpty("QUOTENAME returns NULL past 128 characters, so the fix text vanishes for a long name; use QUOTENAME(LEFT(<name>, 128))");
        }

        /// <summary>
        /// (b) STRUCTURE: DBCC CHECKCONSTRAINTS finds a constraint outside dbo only by its schema-qualified name (error 2501
        /// otherwise, PROVED 2026-10-27). In every executed text, every + chain holding the literal "DBCC CHECKCONSTRAINTS ("
        /// holds a QUOTENAME of the schema name (a column of an alias bound to sys.schemas in the chain's query, or
        /// SCHEMA_NAME / OBJECT_SCHEMA_NAME) before its last QUOTENAME (the constraint). Read in the executed texts only: in the
        /// script's own tree the literal is part of the dynamic SQL it builds, not a row's chain. The walk must find two chains
        /// (the CHECK and the FK rows).
        /// </summary>
        [Fact]
        public void Every_DBCC_CHECKCONSTRAINTS_row_names_the_schema_before_the_constraint()
        {
            var chains = 0;
            var offenders = new List<string>();
            foreach (var (where, inner, nodes) in Levels())
            {
                if (!inner) continue;
                var queries = nodes.OfType<QuerySpecification>().ToList();
                foreach (var (root, ops) in SpTriageDbNameQuotingCensusTests.AddChains(nodes))
                {
                    if (!ops.Any(o => o is StringLiteral s && s.Value.Contains("DBCC CHECKCONSTRAINTS (", StringComparison.OrdinalIgnoreCase))) continue;
                    chains++;
                    var query = queries.Where(x => SpTriageDbNameQuotingCensusTests.Within(x, root)).OrderBy(x => x.FragmentLength).FirstOrDefault();
                    var schemaAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (query?.FromClause is not null)
                        foreach (var t in nodes.OfType<NamedTableReference>().Where(t => SpTriageDbNameQuotingCensusTests.Within(query.FromClause, t)
                            && string.Equals(t.SchemaObject?.BaseIdentifier?.Value, "schemas", StringComparison.OrdinalIgnoreCase)))
                            schemaAliases.Add(t.Alias?.Value ?? "schemas");
                    var calls = nodes.OfType<FunctionCall>().Where(f => IsQuoteName(f) && SpTriageDbNameQuotingCensusTests.Within(root, f))
                        .OrderBy(f => f.StartOffset).ToList();
                    var last = calls.LastOrDefault();
                    var schemaFirst = calls.FirstOrDefault(f => IsSchemaName(f.Parameters[0], schemaAliases));
                    if (last is null || schemaFirst is null || ReferenceEquals(schemaFirst, last) || schemaFirst.StartOffset > last.StartOffset)
                        offenders.Add($"{where} line {root.StartLine}: {Text(root)}");
                }
            }
            _out.WriteLine($"DBCC CHECKCONSTRAINTS chains: {chains}");
            chains.Should().BeGreaterThanOrEqualTo(2, "the CHECK and the FK trust rows both build a DBCC CHECKCONSTRAINTS row; finding fewer means the walk is blind");
            offenders.Should().BeEmpty("a bare constraint name fails with error 2501 for a constraint outside dbo; name it as N'[schema].[constraint]'");
        }

        private static bool IsSchemaName(ScalarExpression e, HashSet<string> schemaAliases) => Unwrap(e) switch
        {
            ColumnReferenceExpression c when c.MultiPartIdentifier?.Identifiers.Count >= 2 =>
                schemaAliases.Contains(c.MultiPartIdentifier.Identifiers[^2].Value),
            FunctionCall f => string.Equals(f.FunctionName.Value, "SCHEMA_NAME", StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.FunctionName.Value, "OBJECT_SCHEMA_NAME", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

        /// <summary>The integer n of a [N]VARCHAR(n) / [N]CHAR(n) type, or null.</summary>
        private static int? StringLength(DataTypeReference? type) =>
            type is ParameterizedDataTypeReference p
            && new[] { "varchar", "nvarchar", "char", "nchar" }.Contains(p.Name?.BaseIdentifier?.Value ?? "", StringComparer.OrdinalIgnoreCase)
            && p.Parameters.Count == 1 && p.Parameters[0] is IntegerLiteral len && int.TryParse(len.Value, out var k) ? k : null;

        /// <summary>The hex part: CONVERT([N]VARCHAR(8), &lt;binary&gt;, 2), bare or under LOWER/UPPER.</summary>
        private static bool IsEightHex(ScalarExpression e)
        {
            e = Unwrap(e);
            if (e is FunctionCall f && f.Parameters.Count == 1 && (string.Equals(f.FunctionName.Value, "LOWER", StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.FunctionName.Value, "UPPER", StringComparison.OrdinalIgnoreCase))) e = Unwrap(f.Parameters[0]);
            return e is ConvertCall c && StringLength(c.DataType) == 8 && c.Style is IntegerLiteral { Value: "2" };
        }

        /// <summary>The collision suffix ISNULL(N'_' + CONVERT([N]VARCHAR(w), x), N''): its width 1 + w, or null.</summary>
        private static int? SuffixWidth(ScalarExpression e)
        {
            if (Unwrap(e) is not FunctionCall { Parameters.Count: 2 } f || !string.Equals(f.FunctionName.Value, "ISNULL", StringComparison.OrdinalIgnoreCase)
                || Unwrap(f.Parameters[1]) is not StringLiteral { Value: "" }) return null;
            if (Unwrap(f.Parameters[0]) is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } chain) return null;
            var ops = new List<ScalarExpression>();
            SpTriageDbNameQuotingCensusTests.FlattenAdd(chain, ops);
            if (ops.Count != 2 || Unwrap(ops[0]) is not StringLiteral { Value: "_" } || Unwrap(ops[1]) is not ConvertCall c) return null;
            return StringLength(c.DataType) is int w ? 1 + w : null;
        }

        /// <summary>
        /// (d) STRUCTURE (lane sp-triage-section-18-index-suggestions, 2026-11-14): the section-18 missing-index name keeps its
        /// hash inside 128 characters, so QUOTENAME never returns NULL and two suggestions on one long table name never share
        /// a name. The site is the QUOTENAME whose argument is the + chain LEFT(&lt;readable&gt;, n) + N'_' + &lt;8 hex&gt;
        /// [+ ISNULL(N'_' + CONVERT(NVARCHAR(w), &lt;index_handle&gt;), N'')], found from the tree in either level; &lt;8 hex&gt;
        /// is CONVERT([N]VARCHAR(8), &lt;hash&gt;, 2), bare or under LOWER/UPPER. Its width n + 1 + 8 (+ 1 + w) must be at most
        /// 128; a part this row cannot size counts as too wide. The walk must find exactly one such site.
        /// </summary>
        [Fact]
        public void The_missing_index_name_keeps_its_hash_inside_128_characters()
        {
            const int TooWide = 1_000_000;
            var sites = new List<(string Where, int Width, string Text)>();
            foreach (var (where, _, nodes) in Levels())
            {
                foreach (var q in nodes.OfType<FunctionCall>().Where(IsQuoteName))
                {
                    if (Unwrap(q.Parameters[0]) is not BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } chain) continue;
                    var ops = new List<ScalarExpression>();
                    SpTriageDbNameQuotingCensusTests.FlattenAdd(chain, ops);
                    if (ops.Count < 2 || Unwrap(ops[0]) is not LeftFunctionCall left || left.Parameters.Count != 2
                        || Unwrap(ops[1]) is not StringLiteral { Value: "_" }) continue;
                    var n = Unwrap(left.Parameters[1]) is IntegerLiteral il && int.TryParse(il.Value, out var k) ? k : TooWide;
                    var width = ops.Count >= 3 && IsEightHex(ops[2]) ? n + 1 + 8 : TooWide;
                    if (ops.Count == 4) width += SuffixWidth(ops[3]) ?? TooWide;
                    else if (ops.Count > 4) width = TooWide;
                    sites.Add(($"{where} line {q.StartLine}", width, Text(q)));
                }
            }
            foreach (var s in sites) _out.WriteLine($"{s.Where}: width {s.Width}: {s.Text}");
            sites.Should().ContainSingle("section 18 builds ONE missing-index name as QUOTENAME(LEFT(<readable>, n) + N'_' + <8 hex> [+ suffix]); none means it moved or lost its hash");
            sites[0].Width.Should().BeLessThanOrEqualTo(128, "LEFT(<readable>, n) + N'_' + 8 hex [+ N'_' + index_handle] must fit in 128, or QUOTENAME returns NULL and the row's statement vanishes");
        }

        /// <summary>
        /// (e) TRIPWIRE on CHARACTERS and column names, NOT THE GUARANTEE (lane sp-triage-section-18-index-suggestions,
        /// 2026-11-14). Section 18 once spliced a SELECT (the "&lt; be clever here &gt;" marker, built in a [BeingClever]
        /// column) into its Details, so the reader had to run a query to get the statement, and the splice broke on two keys
        /// (Msg 102 near 't' on copies before dev 3303c7bb) and on long names (the 2,000 cut). It must not come back: no
        /// string literal in the script or in any executed text carries the marker, and no column is named BeingClever
        /// (select-list alias, column definition or column reference). The haystack floor proves the walk read the executed
        /// texts.
        /// </summary>
        [Fact]
        public void No_text_or_column_brings_back_the_being_clever_splice()
        {
            const string Marker = "< be clever here >";
            var offenders = new List<string>();
            var inner = 0;
            foreach (var (where, isInner, nodes) in Levels())
            {
                if (isInner) inner++;
                foreach (var s in nodes.OfType<StringLiteral>().Where(s => s.Value.Contains(Marker, StringComparison.OrdinalIgnoreCase)))
                    offenders.Add($"{where} line {s.StartLine}: a literal carries the marker");
                foreach (var s in nodes.OfType<SelectScalarExpression>().Where(s => string.Equals(s.ColumnName?.Value, "BeingClever", StringComparison.OrdinalIgnoreCase)))
                    offenders.Add($"{where} line {s.StartLine}: a select-list column named BeingClever");
                foreach (var c in nodes.OfType<ColumnDefinition>().Where(c => string.Equals(c.ColumnIdentifier?.Value, "BeingClever", StringComparison.OrdinalIgnoreCase)))
                    offenders.Add($"{where} line {c.StartLine}: a table column named BeingClever");
                foreach (var c in nodes.OfType<ColumnReferenceExpression>().Where(c => c.MultiPartIdentifier is not null && c.MultiPartIdentifier.Identifiers.Count > 0
                    && string.Equals(c.MultiPartIdentifier.Identifiers[^1].Value, "BeingClever", StringComparison.OrdinalIgnoreCase)))
                    offenders.Add($"{where} line {c.StartLine}: a reference to a column named BeingClever");
            }
            _out.WriteLine($"executed texts read: {inner}");
            inner.Should().BeGreaterThan(20, "most per-database dynamic SQL parses with the placeholder; reading few executed texts means the walk is blind");
            offenders.Should().BeEmpty("section 18 Details is one runnable CREATE INDEX or a note, never a query the reader must run");
        }
    }
}
