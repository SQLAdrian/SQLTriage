/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I2 clean-up is complete (lane bundle-client-reported-sqltriage-bugs, D3): every TABLE in master.dbo that an ENABLED
    /// Full Diagnostics script creates is (a) a table candidate of <see cref="DiagnosticProcedureCleanup.TableCandidatesOf"/>
    /// and (b) named by the disclosure the confirm dialog shows (its static objects or the footprint's runtime objects).
    ///
    /// <para>STRUCTURAL: the created tables are read with ScriptDom (TSql160Parser, per GO batch, the parser
    /// RawDiagnosticsDisclosure.Analyse uses), never by a character scan. Two halves. Static: every
    /// <see cref="CreateTableStatement"/> whose name is not a #temp table and whose database is absent or master. Dynamic
    /// (the result tables a procedure builds in dynamic SQL, which ScriptDom cannot see inside): the output-table
    /// parameter, @OutputTableName or @ExportTableName, read from the config's EXEC line (<see cref="ExecuteParameter"/>)
    /// or else from the procedure's own default (<see cref="ProcedureParameter"/>), when its database parameter
    /// (@OutputDatabaseName / @ExportDBName) is master. A script whose output table is named some other way is invisible to
    /// this census; that is its known gap.</para>
    /// </summary>
    public class DiagnosticOutputTableCleanupCensusTests
    {
        private readonly ITestOutputHelper _out;
        public DiagnosticOutputTableCleanupCensusTests(ITestOutputHelper output) => _out = output;

        private static readonly string[] TableParams = { "@OutputTableName", "@ExportTableName" };
        private static readonly string[] DatabaseParams = { "@OutputDatabaseName", "@ExportDBName" };

        private static List<ScriptConfiguration> EnabledShippedScripts() =>
            JsonSerializer.Deserialize<List<ScriptConfiguration>>(ShippedConfig.ReadAllText("script-configurations.json"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
                .Where(c => c.Enabled)
                .ToList();

        private sealed class Finder : TSqlFragmentVisitor
        {
            public readonly List<SchemaObjectName> Creates = new();
            public readonly Dictionary<string, string?> Defaults = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string?> Args = new(StringComparer.OrdinalIgnoreCase);

            public override void ExplicitVisit(CreateTableStatement node) { Creates.Add(node.SchemaObjectName); base.ExplicitVisit(node); }

            public override void ExplicitVisit(ProcedureParameter node)
            {
                if (node.VariableName?.Value is { } n && !Defaults.ContainsKey(n))
                    Defaults[n] = (node.Value as StringLiteral)?.Value;
                base.ExplicitVisit(node);
            }

            public override void ExplicitVisit(ExecuteParameter node)
            {
                if (node.Variable?.Name is { } n && !Args.ContainsKey(n))
                    Args[n] = (node.ParameterValue as StringLiteral)?.Value;
                base.ExplicitVisit(node);
            }
        }

        private static Finder Parse(string text, Finder? into = null)
        {
            var f = into ?? new Finder();
            foreach (var batch in SqlGoBatchSplitter.Split(text ?? "").Where(b => !string.IsNullOrWhiteSpace(b)))
                new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(batch), out _)?.Accept(f);
            return f;
        }

        /// <summary>The tables in master.dbo the script creates: static CREATE TABLEs and the declared output table.</summary>
        internal static List<string> CreatedTables(ScriptConfiguration c, string scriptText)
        {
            var script = Parse(scriptText);
            var exec = Parse(c.ExecutionParameters ?? "");
            var tables = script.Creates
                .Where(n => n.BaseIdentifier?.Value is { } b && !b.StartsWith("#", StringComparison.Ordinal))
                .Where(n => n.DatabaseIdentifier is null || string.Equals(n.DatabaseIdentifier.Value, "master", StringComparison.OrdinalIgnoreCase))
                .Where(n => n.SchemaIdentifier is null || string.Equals(n.SchemaIdentifier.Value, "dbo", StringComparison.OrdinalIgnoreCase))
                .Select(n => n.BaseIdentifier.Value)
                .ToList();

            string? Value(string[] names)
            {
                foreach (var n in names)
                    if (exec.Args.TryGetValue(n, out var a) && a is not null) return a;
                foreach (var n in names)
                    if (script.Defaults.TryGetValue(n, out var d) && d is not null) return d;
                return null;
            }

            var output = Value(TableParams);
            var database = Value(DatabaseParams);
            if (output is not null && (database is null || string.Equals(database.Trim('[', ']'), "master", StringComparison.OrdinalIgnoreCase)))
                tables.Add(output.Trim('[', ']'));
            return tables.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        [Fact]
        public void Every_table_an_enabled_script_creates_is_a_clean_up_candidate_and_is_disclosed()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var enabled = EnabledShippedScripts();
            enabled.Should().NotBeEmpty();
            var disclosure = RawDiagnosticsDisclosure.ForSelected(enabled, root, (key, sha) => ScriptHashSource.Release);
            var candidates = DiagnosticProcedureCleanup.TableCandidatesOf(disclosure).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var failures = new List<string>();
            var found = 0;
            foreach (var c in enabled)
            {
                var d = disclosure.Single(x => x.ScriptFile == c.ScriptPath);
                d.ParseFailed.Should().BeFalse($"{c.ScriptPath} must parse, or this census reads nothing from it");
                var disclosed = d.Objects.Concat(d.RuntimeObjects)
                    .Where(o => o.Kind == DisclosedKind.Table && string.Equals(o.Database, "master", StringComparison.OrdinalIgnoreCase))
                    .Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var text = File.ReadAllText(Path.Combine(root, "scripts", c.ScriptPath));
                foreach (var t in CreatedTables(c, text))
                {
                    found++;
                    _out.WriteLine($"{c.ScriptPath}: creates master.dbo.{t}; candidate={candidates.Contains(t)} disclosed={disclosed.Contains(t)}");
                    if (!candidates.Contains(t)) failures.Add($"{c.ScriptPath}: dbo.{t} is not a clean-up table candidate");
                    if (!disclosed.Contains(t)) failures.Add($"{c.ScriptPath}: dbo.{t} is not in the disclosure (raw-diagnostics-footprint.json runtimeObjects)");
                }
            }
            found.Should().BeGreaterThan(0, "the enumerator found no created table at all: it is broken, not the scripts clean");
            failures.Should().BeEmpty();
        }

        private sealed class ObjectIdFinder : TSqlFragmentVisitor
        {
            public readonly List<string> Names = new();
            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.Count > 0 && node.Parameters[0] is StringLiteral s)
                    Names.Add(s.Value);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>Lane bundle-client-reported-sqltriage-bugs: sp_triage's OBJECT_ID guards on the security checklist name
        /// the table stpChecklist_Seguranca creates (both read with ScriptDom). The SELECTs inside sp_triage's dynamic SQL
        /// are strings to ScriptDom and are not seen here.</summary>
        [Fact]
        public void Sp_triage_reads_the_checklist_table_stpChecklist_creates()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var stp = EnabledShippedScripts().Single(c => c.ScriptPath == "stpChecklist_Seguranca.sql");
            var created = CreatedTables(stp, File.ReadAllText(Path.Combine(root, "scripts", stp.ScriptPath)));
            created.Should().ContainSingle();
            var finder = new ObjectIdFinder();
            foreach (var batch in SqlGoBatchSplitter.Split(File.ReadAllText(Path.Combine(root, "scripts", "SQLDBA.ORG.sp_triage.sql")))
                         .Where(x => !string.IsNullOrWhiteSpace(x)))
                new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(batch), out _)?.Accept(finder);
            var reads = finder.Names.Where(n => n.Contains("Checklist", StringComparison.OrdinalIgnoreCase)).ToList();
            reads.Should().NotBeEmpty("sp_triage guards its checklist read with OBJECT_ID");
            reads.Select(n => n.Split('.').Last().Trim('[', ']')).Should().OnlyContain(n => n == created[0],
                "sp_triage must read the table stpChecklist writes");
        }

        [Fact]
        public void The_enumerator_reads_an_exec_argument_and_a_procedure_default()
        {
            var c = new ScriptConfiguration { ScriptPath = "x.sql", ExecutionParameters = "EXEC dbo.p @OutputDatabaseName = 'master', @OutputTableName = 'from_exec';" };
            CreatedTables(c, "CREATE PROCEDURE dbo.p @OutputDatabaseName NVARCHAR(20) = 'master', @OutputTableName NVARCHAR(50) = 'from_default' AS SELECT 1;\nGO\nCREATE TABLE dbo.s (i INT);\nGO\nCREATE TABLE #t (i INT);\n")
                .Should().BeEquivalentTo(new[] { "s", "from_exec" });
            var d = new ScriptConfiguration { ScriptPath = "y.sql", ExecutionParameters = "EXEC dbo.p" };
            CreatedTables(d, "CREATE PROCEDURE dbo.p @ExportDBName NVARCHAR(20) = 'master', @ExportTableName NVARCHAR(50) = 'from_default' AS SELECT 1;")
                .Should().BeEquivalentTo(new[] { "from_default" });
            CreatedTables(d, "CREATE PROCEDURE dbo.p @ExportDBName NVARCHAR(20) = 'tempdb', @ExportTableName NVARCHAR(50) = 'elsewhere' AS SELECT 1;")
                .Should().BeEmpty("a table outside master is not the master clean-up's");
        }
    }
}
