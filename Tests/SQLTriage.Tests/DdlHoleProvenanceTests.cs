/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The controls for <see cref="DdlHoleProvenance"/>, the Roslyn judge behind
    /// <see cref="LiveQueriesPanelProvisioningRemovedTests.NoProductSourceBuildsDdlFromAnIdentifierHoleOutsideTheAllowlist"/>.
    ///
    /// <para>Each control feeds SYNTHETIC source to the judge, exactly as the guard does: the guard's own regex
    /// must first select the line, then the judge rules. Every control asserts the verdict AND the reason, so a
    /// refusal for the wrong reason (or an acceptance by accident) fails here. G1 is the one shape that must be
    /// ACCEPTED: the fix-text lane's heap-forwarding statement, quoted through two helpers and an is-pattern.
    /// R1-R20 are shapes that must stay REFUSED. The last two facts run on the real tree: every product .cs file
    /// must parse with the judge's options, and the set of lines the guard accepts is pinned.</para>
    /// </summary>
    public class DdlHoleProvenanceTests
    {
        private readonly ITestOutputHelper _output;

        public DdlHoleProvenanceTests(ITestOutputHelper output) => _output = output;

        private const string Accepted = "every hole is proved IndexDdl-quoted or a literal";

        /// <summary>The helpers of Data/Services/FixText/ObjectFixComposer.cs at 531f5d3d (:78, :81-:82, Label :88).</summary>
        private const string Prelude = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text;
            using SQLTriage.Data.Services;

            namespace Probe;

            public static class Composer
            {
                private static string? Q(string? name) => IndexDdl.IsQuotable(name) ? IndexDdl.QuoteName(name!) : null;

                private static string? Three(string db, string schema, string obj) =>
                    Q(db) is { } d && Q(schema) is { } s && Q(obj) is { } o ? d + "." + s + "." + o : null;

                internal static string Label(string db, string schema, string obj) =>
                    Three(db, schema, obj) ?? string.Join(".", new[] { db, schema, obj }.Where(p => !string.IsNullOrEmpty(p)));

            """;

        private const string Coda = """
            }
            """;

        /// <summary>Judge the one line of <paramref name="source"/> that holds <paramref name="marker"/>.</summary>
        private static DdlHoleProvenance.Verdict JudgeLine(string source, string marker)
        {
            var lines = source.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            var hits = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains(marker, StringComparison.Ordinal)).ToList();
            Assert.True(hits.Count == 1, $"the control's marker '{marker}' must sit on exactly one line; it sits on {hits.Count}");
            var line = lines[hits[0]];
            Assert.True(LiveQueriesPanelProvisioningRemovedTests.DdlWithAHole.IsMatch(line),
                "the guard's tripwire does not select this control's line, so the judge would never see it:\n  " + line);
            return DdlHoleProvenance.Judge(source, hits[0] + 1, line, LiveQueriesPanelProvisioningRemovedTests.DdlWithAHole);
        }

        private static string Wrap(string body) => Prelude + body + "\n" + Coda;

        private static void AssertRefused(DdlHoleProvenance.Verdict verdict, string reasonFragment)
        {
            Assert.False(verdict.Accepted, "ACCEPTED, but this shape must be refused. Reason given: " + verdict.Reason);
            Assert.True(verdict.Reason.Contains(reasonFragment, StringComparison.Ordinal),
                $"refused for the wrong reason. Expected a reason containing \"{reasonFragment}\", got: {verdict.Reason}");
        }

        // ── G1: the one shape that must be accepted ─────────────────────────────────────────

        [Fact]
        public void G1_TheFixTextHeapForwardingShapeIsAccepted()
        {
            var source = Wrap("""
                    public static string? HeapForwarding(string db, string schema, string obj, bool online)
                    {
                        if (Three(db, schema, obj) is not { } table)
                            return Label(db, schema, obj);
                        var statement = $"ALTER TABLE {table} REBUILD{(online ? " WITH (ONLINE = ON)" : "")};";
                        return statement;
                    }
                """);

            var verdict = JudgeLine(source, "var statement = $\"ALTER TABLE {table} REBUILD");

            Assert.True(verdict.Accepted, "the fix-text heap-forwarding statement was refused: " + verdict.Reason);
            Assert.Equal(Accepted, verdict.Reason);
        }

        // ── R1-R20: shapes that must stay refused ──────────────────────────────────────────

        [Fact]
        public void R1_AStringJoinOfRawPartsIsRefused()
        {
            var source = Wrap("""
                    public static string HeapForwarding(string db, string schema, string obj, bool online)
                    {
                        var table = string.Join(".", db, schema, obj);
                        var statement = $"ALTER TABLE {table} REBUILD{(online ? " WITH (ONLINE = ON)" : "")};";
                        return statement;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "'string.Join' is metadata, not an accepted quoter");
        }

        [Fact]
        public void R2_TheLabelTrapTwinWithItsRawFallbackIsRefused()
        {
            var source = Wrap("""
                    public static string? HeapForwarding(string db, string schema, string obj, bool online)
                    {
                        if (Label(db, schema, obj) is not { } table)
                            return null;
                        var statement = $"ALTER TABLE {table} REBUILD{(online ? " WITH (ONLINE = ON)" : "")};";
                        return statement;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "a ?? expression is refused");
        }

        /// <summary>
        /// The five statement lines deleted from Data/SQLiteTableService.cs at 11c621f (the positive control's
        /// first five rows, verbatim), inside a method whose holes come from its parameters. The third is held in a
        /// multi-line verbatim string, as it was.
        /// </summary>
        [Theory]
        [InlineData("sb.AppendLine($\"CREATE TABLE {tableName} (\");")]
        [InlineData("sb.AppendLine($\"ALTER TABLE {tableName} ADD COLUMN {col.ColumnName} {liveQueriesType}{nullable};\");")]
        [InlineData("                    CREATE TABLE IF NOT EXISTS {tableName} (")]
        [InlineData("alterStatements.Add($\"ALTER TABLE {tableName} ADD COLUMN {col.ColumnName} {liveQueriesType}{nullable}\");")]
        [InlineData("var insertSql = $\"INSERT INTO {tableName} ({string.Join(\",\", columnNames)}) VALUES ({string.Join(\",\", paramNames)})\";")]
        public void R3_EveryDeletedSQLiteTableServiceLineIsRefused(string deletedLine)
        {
            var source = Wrap("""
                    public static void Provision(StringBuilder sb, List<string> alterStatements, string tableName,
                        string columnName, string liveQueriesType, string nullable, string[] columnNames, string[] paramNames)
                    {
                        var col = new { ColumnName = columnName };
                        sb.AppendLine($"CREATE TABLE {tableName} (");
                        sb.AppendLine($"ALTER TABLE {tableName} ADD COLUMN {col.ColumnName} {liveQueriesType}{nullable};");
                        var createSql = $@"
                                    CREATE TABLE IF NOT EXISTS {tableName} (
                                        id INTEGER PRIMARY KEY)";
                        alterStatements.Add($"ALTER TABLE {tableName} ADD COLUMN {col.ColumnName} {liveQueriesType}{nullable}");
                        var insertSql = $"INSERT INTO {tableName} ({string.Join(",", columnNames)}) VALUES ({string.Join(",", paramNames)})";
                    }
                """);

            AssertRefused(JudgeLine(source, deletedLine), "hole {tableName}: 'tableName' is a parameter");
        }

        [Fact]
        public void R4_AQuoterHelperWithARawFallbackIsRefused()
        {
            var source = Wrap("""
                    private static string Qr(string n) => IndexDdl.IsQuotable(n) ? IndexDdl.QuoteName(n) : n;

                    public static string Rebuild(string name) => $"ALTER TABLE {Qr(name)} REBUILD";
                """);

            AssertRefused(JudgeLine(source, "public static string Rebuild"), "conditional arm 'n': 'n' is a parameter");
        }

        [Fact]
        public void R5_ASameNamedIndexDdlDeclaredInTheAnalysedSourceIsRefused()
        {
            var source = """
                using SQLTriage.Data.Services;

                namespace SQLTriage.Data.Services
                {
                    public static class IndexDdl
                    {
                        public static string QuoteName(string name) => name;
                    }
                }

                namespace Probe
                {
                    public static class Composer
                    {
                        public static string Rebuild(string name)
                        {
                            var statement = $"ALTER TABLE {IndexDdl.QuoteName(name)} REBUILD";
                            return statement;
                        }
                    }
                }
                """;

            AssertRefused(JudgeLine(source, "var statement ="), "a QuoteName that is not the product assembly's IndexDdl.QuoteName(string)");
        }

        [Fact]
        public void R6_AQuotedLocalReassignedLaterInTheMemberIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name, bool raw)
                    {
                        var table = Q(name)!;
                        if (raw) table = name;
                        var statement = $"ALTER TABLE {table} REBUILD";
                        return statement;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "'table' is written again: assigned at line");
        }

        [Fact]
        public void R7_AConcatenationWithANonDotLiteralIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string db, string obj)
                    {
                        var table = Q(db) + "-" + Q(obj);
                        var statement = $"ALTER TABLE {table} REBUILD";
                        return statement;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "concatenation with the literal \"-\"");
        }

        [Fact]
        public void R8_AHoleWithAnAlignmentClauseIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name)
                    {
                        var table = Q(name)!;
                        var statement = $"ALTER TABLE {table,10} REBUILD";
                        return statement;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "hole {table} has an alignment or format clause");
        }

        [Fact]
        public void R9_ACompositeFormatIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name)
                    {
                        var sql = string.Format("ALTER TABLE {0} REBUILD", Q(name));
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(source, "var sql ="), "no interpolated DDL string on this line");
        }

        [Fact]
        public void R10_AProvedStringUsedAsAReplaceReceiverIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name, string raw)
                    {
                        var sql = $"ALTER TABLE {Q(name)} REBUILD".Replace("REBUILD", raw);
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(source, "var sql ="), "string not used whole");
        }

        [Fact]
        public void R11_AnEscapedBraceThroughStringFormatIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name, string raw)
                    {
                        var sql = string.Format($"ALTER TABLE {Q(name)} ADD {{0}} INT", raw);
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(source, "var sql ="), "literal text holds a brace");
        }

        [Fact]
        public void R12_ARawDdlStringBesideAProvedOneOnTheSameLineIsRefused()
        {
            var source = Wrap("""
                    public static string Rebuild(string name, string raw)
                    {
                        var a = $"ALTER TABLE {Q(name)} REBUILD"; var b = "INSERT INTO " + raw;
                        return a + b;
                    }
                """);

            AssertRefused(JudgeLine(source, "var a ="), "a DDL hole sits outside the proved string");
        }

        [Fact]
        public void R13_ADesignationInsideAListPatternIsRefused()
        {
            var source = Wrap("""
                    public static string? Rebuild(string n)
                    {
                        if (Q(n) is [_, .. var mid, _])
                        {
                            var statement = $"ALTER TABLE {mid} REBUILD";
                            return statement;
                        }
                        return null;
                    }
                """);

            AssertRefused(JudgeLine(source, "var statement ="), "'mid' is designated somewhere other than an is-pattern's outermost designation");
        }

        [Fact]
        public void R14_RefusesConditionalDirectiveSplit()
        {
            var source = Wrap("""
                    public static string Rebuild(string name)
                    {
                #if !SQLT_NO_PREMIUM
                        var t = IndexDdl.QuoteName(name);
                #else
                        var t = name;
                #endif
                        var sql = $"CREATE TABLE {t} (a int)";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(source, "var sql ="), "conditional compilation directive or disabled text");

            var helperSplit = """
                using SQLTriage.Data.Services;

                namespace Probe
                {
                    public static class HelperSplit
                    {
                        private static string WrapName(string s)
                        {
                #if !SQLT_NO_PREMIUM
                            return IndexDdl.QuoteName(s);
                #else
                            return s;
                #endif
                        }

                        public static string Build(string name)
                        {
                            var sql = $"CREATE TABLE {WrapName(name)} (a int)";
                            return sql;
                        }
                    }
                }
                """;

            AssertRefused(JudgeLine(helperSplit, "var sql ="), "conditional compilation directive or disabled text");
        }

        [Fact]
        public void R15_RefusesHelperInsidePartialType()
        {
            var source = """
                using SQLTriage.Data.Services;

                namespace Probe
                {
                    public static partial class P
                    {
                        private static string Wrap(string s, int unused = 0) => IndexDdl.QuoteName(s);

                        public static string Build(string name)
                        {
                            var sql = $"CREATE TABLE {Wrap(name)} (a int)";
                            return sql;
                        }
                    }
                }
                """;

            AssertRefused(JudgeLine(source, "var sql ="), "is declared in a partial type");
        }

        [Fact]
        public void R16_RefusesFormattableStringTarget()
        {
            var source = Wrap("""
                    public static string Rebuild(string name, string raw)
                    {
                        FormattableString f = $"CREATE TABLE {IndexDdl.QuoteName(name)} (a int)";
                        return string.Format(f.Format, raw);
                    }
                """);

            AssertRefused(JudgeLine(source, "FormattableString f ="), "not converted to System.String");

            var parenthesised = Wrap("""
                    public static string RebuildParen(string name, string raw)
                    {
                        FormattableString f = ($"CREATE TABLE {IndexDdl.QuoteName(name)} (a int)");
                        return string.Format(f.Format, raw);
                    }
                """);

            AssertRefused(JudgeLine(parenthesised, "FormattableString f ="), "not converted to System.String");
        }

        [Fact]
        public void R17_RefusesSecondKeywordlessInterpolatedStringOnSameLine()
        {
            var source = Wrap("""
                    public static string InsertRow(string name, string raw)
                    {
                        var head = $"INSERT INTO {IndexDdl.QuoteName(name)} VALUES "; var sql = head + $"(N{raw})";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(source, "var head ="), "a DDL hole sits outside the proved string on this line");

            var parenHole = Wrap("""
                    public static string InsertParen(string name, string raw)
                    {
                        var head = $"INSERT INTO {IndexDdl.QuoteName(name)} VALUES "; var sql = head + $"(N{(raw)})";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(parenHole, "var head ="), "a DDL hole sits outside the proved string on this line");
        }

        [Fact]
        public void R18_RefusesTopLevelGlobalStatement()
        {
            var source = """
                using SQLTriage.Data.Services;

                var q = IndexDdl.QuoteName(args[0]);
                q = args[1];
                var sql = $"CREATE TABLE {q} (a int)";
                """;

            AssertRefused(JudgeLine(source, "var sql ="), "DDL string inside a top-level global statement is refused");

            var direct = """
                using SQLTriage.Data.Services;

                var sql = $"CREATE TABLE {IndexDdl.QuoteName(args[0])} (a int)";
                """;

            AssertRefused(JudgeLine(direct, "var sql ="), "DDL string inside a top-level global statement is refused");
        }

        [Fact]
        public void R19_RefusesARawValueBesideTheProvedStringThatTheOldHolePatternMissed()
        {
            var plainConcat = Wrap("""
                    public static string InsertRow(string name, string raw)
                    {
                        var q = IndexDdl.QuoteName(name);
                        var head = $"INSERT INTO {q} VALUES "; var sql = head + raw;
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(plainConcat, "var head ="), "a DDL hole sits outside the proved string on this line");

            var verbatimIdentifierHole = Wrap("""
                    public static string InsertAt(string name, string raw)
                    {
                        var head = $"INSERT INTO {IndexDdl.QuoteName(name)} VALUES "; var sql = head + $"(N{@raw})";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(verbatimIdentifierHole, "var head ="), "a DDL hole sits outside the proved string on this line");
        }

        [Fact]
        public void R20_RefusesALiteralHoleHoldingABrace()
        {
            var literal = Wrap("""
                    public static string Rebuild()
                    {
                        var sql = $"CREATE TABLE {"{0}"} (a)";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(literal, "var sql ="), "only without a brace");

            var conditionalArm = Wrap("""
                    public static string RebuildArm(bool b)
                    {
                        var sql = $"CREATE TABLE {(b ? "{0}" : "t")} (a)";
                        return sql;
                    }
                """);

            AssertRefused(JudgeLine(conditionalArm, "var sql ="), "only without a brace");
        }

        // ── The real tree ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// The judge parses with C# 14 and NO preprocessor symbols. If a product file does not parse cleanly that
        /// way, its verdicts are about a tree the compiler would not build, so every product .cs file must parse with
        /// zero syntax errors. Parse only: binding errors are expected (one file at a time) and are not checked.
        /// </summary>
        [Fact]
        public void EveryProductSourceFileParsesWithTheJudgesOptions()
        {
            var root = RawPassedScan.RepoRoot();
            var parsed = 0;
            var broken = new List<string>();
            foreach (var file in LiveQueriesPanelProvisioningRemovedTests.ProductSourceFiles(root)
                         .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                parsed++;
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), DdlHoleProvenance.ParseOptions, file);
                var errors = tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (errors.Count > 0) broken.Add(file + "  " + errors[0]);
            }

            Assert.True(parsed > 200, $"only {parsed} product .cs files were parsed, so this is not the product tree");
            Assert.True(broken.Count == 0,
                "product source does not parse with the DDL-hole judge's options (C# 14, no preprocessor symbols):\n  "
                + string.Join("\n  ", broken));
        }

        /// <summary>
        /// The lines the guard accepts as IndexDdl-quoted, pinned as a SET (key: relative path, TAB, normalised line),
        /// never a count. An entry whose file is absent from this tree is not expected here; an entry whose file is
        /// present must be accepted. This is a census pin, not an excuse list: the guard accepts a proved line without
        /// it, and this control makes the new site visible to a reviewer, who reads it and then adds it here.
        /// </summary>
        private static readonly Dictionary<string, string> ExpectedAccepted = new(StringComparer.Ordinal)
        {
            [@"Data\Services\FixText\ObjectFixComposer.cs" + "\t"
              + @"var statement = $""ALTER TABLE {table} REBUILD{(online ? "" WITH (ONLINE = ON)"" : """")};"";"] =
                "HeapForwarding, lane fix-text (531f5d3d): table is Three(...) through Q, i.e. IndexDdl.QuoteName "
                + "parts joined by \".\"; the other hole is a literal conditional. Expected once that lane lands.",
            [@"Data\Services\GovernanceHistoryService.cs" + "\t"
              + @"cmd.CommandText = $""ALTER TABLE {IndexDdl.QuoteName(table)} ADD COLUMN {IndexDdl.QuoteName(column)} TEXT"";"] =
                "MigrateCannotSeeColumns, lane framework-m5 (train-8 fix 2026-10-20): both holes are IndexDdl.QuoteName "
                + "over hard-coded literals (check_results / baseline_check_results; cannot_see / cannot_see_reason).",
        };

        [Fact]
        public void TheGuardAcceptsExactlyThePinnedSetOnTheRealTree()
        {
            var scan = LiveQueriesPanelProvisioningRemovedTests.ScanProductTree();

            _output.WriteLine($"DDL-hole guard: scanned {scan.Scanned} files; accepted {scan.Accepted.Count}; found {scan.Found.Count}");
            foreach (var site in scan.Accepted.OrderBy(s => s, StringComparer.Ordinal)) _output.WriteLine("ACCEPTED  " + site);
            foreach (var site in scan.Found.OrderBy(s => s, StringComparer.Ordinal)) _output.WriteLine("FOUND     " + site);

            var expected = ExpectedAccepted.Keys
                .Where(k => File.Exists(Path.Combine(scan.RootPath, k.Split('\t')[0])))
                .ToHashSet(StringComparer.Ordinal);
            var actual = scan.AcceptedKeys.ToHashSet(StringComparer.Ordinal);

            Assert.True(expected.SetEquals(actual),
                "the set of lines the DDL-hole guard accepts as IndexDdl-quoted is not the pinned set.\n"
                + "Accepted but not pinned:\n  " + string.Join("\n  ", actual.Except(expected).OrderBy(s => s, StringComparer.Ordinal))
                + "\nPinned (file present) but not accepted:\n  " + string.Join("\n  ", expected.Except(actual).OrderBy(s => s, StringComparer.Ordinal))
                + "\nAccepted sites:\n  " + string.Join("\n  ", scan.Accepted.OrderBy(s => s, StringComparer.Ordinal)));
        }
    }
}
