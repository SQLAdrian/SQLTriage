/* In the name of God, the Merciful, the Compassionate */

#nullable enable

/*
 * ShippedScriptIdentityInsertCensusTests - every SET IDENTITY_INSERT ... ON in a shipped script targets a table
 * that has an IDENTITY column (lane sp-triage-sql2025-dbcc-loginfo, 2026-10-09).
 *
 * THE INVARIANT (I3). For every shipped .sql file, each SET IDENTITY_INSERT <t> ON names a table for which the
 * SAME file declares an IDENTITY column: a CREATE TABLE <t> column, or an ALTER TABLE <t> ADD column, carrying
 * IDENTITY(...). SQL Server refuses IDENTITY_INSERT on a table without one (Msg 8106) and aborts the batch.
 *
 * WHAT WAS WRONG. scripts\SQLDBA.ORG.sp_triage.sql set IDENTITY_INSERT ON for #output_sqldba_org_sp_triage_dbccloginfo,
 * whose id column is [INT] NULL, in the per-database file/VLF loop. Every server with an AG database that loop read
 * (on this box AG2, SQL Server 2025) died there with Msg 8106 and returned one row. Present since the initial commit.
 *
 * HOW THE SITES ARE FOUND (generation rule 2b: the enumerator reads STRUCTURE). The shipped set is the MSBuild item
 * tree of SQLTriage.csproj (ShippedSqlOperatorCensusTests.ShippedSqlFiles), less its one Unparseable entry. Each file
 * is parsed by ScriptDom TSql160Parser with zero errors required; SetIdentityInsertStatement (IsOn), CreateTableStatement
 * and AlterTableAddTableElementStatement nodes are read from the syntax tree, and table names match on the base
 * identifier, ignoring case.
 *
 * THE TRIPWIRE (CHARACTERS, not structure, and so not the guarantee): an Unparseable file is scanned for
 * "IDENTITY_INSERT"; a hit fails until someone looks at it.
 *
 * WHAT THIS CLASS DOES NOT SEE (2026-10-09):
 *   - IDENTITY_INSERT, CREATE TABLE or ALTER TABLE inside a dynamic-SQL string literal: the parser sees a string.
 *     (SQLWATCH 01_CreateSQLWATCHDB.sql:16524-16601 does exactly that, and is outside ShippedSqlFiles anyway);
 *   - a table created in another file or another session (a permanent table): such a SET is reported as an offender
 *     and must be looked at, never silently passed;
 *   - an IDENTITY column made by SELECT ... INTO with the IDENTITY() function (none measured; it would show as an offender).
 *
 * Reads SOURCE files only, so it runs in BOTH profiles and needs no SQL Server.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

public sealed class ShippedScriptIdentityInsertCensusTests
{
    private const string SpTriageFile = @"scripts\SQLDBA.ORG.sp_triage.sql";

    private readonly ITestOutputHelper _out;

    public ShippedScriptIdentityInsertCensusTests(ITestOutputHelper output) => _out = output;

    /// <summary>What one parsed file holds: tables with an IDENTITY column, and every IDENTITY_INSERT ON.</summary>
    private sealed class IdentityVisitor : TSqlFragmentVisitor
    {
        public readonly HashSet<string> IdentityTables = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Table, int Line)> InsertOn = new();

        public override void ExplicitVisit(CreateTableStatement node)
        {
            if (node.Definition?.ColumnDefinitions?.Any(c => c.IdentityOptions is not null) == true
                && node.SchemaObjectName?.BaseIdentifier?.Value is { } name)
                IdentityTables.Add(name);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(AlterTableAddTableElementStatement node)
        {
            if (node.Definition?.ColumnDefinitions?.Any(c => c.IdentityOptions is not null) == true
                && node.SchemaObjectName?.BaseIdentifier?.Value is { } name)
                IdentityTables.Add(name);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SetIdentityInsertStatement node)
        {
            if (node.IsOn)
                InsertOn.Add((node.Table?.BaseIdentifier?.Value ?? "<no name>", node.StartLine));
            base.ExplicitVisit(node);
        }
    }

    private static IdentityVisitor Scan(string sql, string label)
    {
        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, $"{label} does not parse ({errors.Count} errors, first at line {errors.FirstOrDefault()?.Line}: "
            + $"{errors.FirstOrDefault()?.Message}). Fix it, or add it to ShippedSqlOperatorCensusTests.Unparseable with a reason.");
        var v = new IdentityVisitor();
        fragment.Accept(v);
        return v;
    }

    private static IEnumerable<string> Offenders(IdentityVisitor v, string label) =>
        v.InsertOn.Where(s => !v.IdentityTables.Contains(s.Table))
            .Select(s => $"{label}:{s.Line}: SET IDENTITY_INSERT {s.Table} ON, but no IDENTITY column is declared for {s.Table} in this file");

    [Fact]
    public void EveryIdentityInsertOn_InAShippedScript_TargetsATableWithAnIdentityColumn()
    {
        var root = FrkContractTests.RepoRoot();
        var offenders = new List<string>();
        var parsed = new List<string>();
        var unparsed = new List<string>();
        var sites = 0;
        foreach (var file in ShippedSqlOperatorCensusTests.ShippedSqlFiles())
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            if (ShippedSqlOperatorCensusTests.Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
            {
                unparsed.Add(file);
                // TRIPWIRE for an excluded file: characters only.
                if (text.Contains("IDENTITY_INSERT", StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{file} (unparsed): names IDENTITY_INSERT; look at it by hand");
                continue;
            }

            var v = Scan(text, file);
            parsed.Add(file);
            sites += v.InsertOn.Count;
            offenders.AddRange(Offenders(v, file));
        }

        // Reported, not pinned: the shipped set moves with the csproj and ShippedSqlOperatorCensusTests owns its count.
        _out.WriteLine($"parsed {parsed.Count} shipped .sql files, {unparsed.Count} unparsed ({string.Join(", ", unparsed)}); "
            + $"{sites} SET IDENTITY_INSERT ... ON site(s) found");
        Assert.Contains(SpTriageFile, parsed, StringComparer.OrdinalIgnoreCase);
        Assert.True(offenders.Count == 0, "IDENTITY_INSERT on a table with no IDENTITY column (Msg 8106 aborts the batch):\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Detection_IsLive_OnSpTriage()
    {
        // Proves the visitor sees real IDENTITY columns in the real file: #output_sqldba_org_sp_triage.ID is IDENTITY(1,1).
        var v = Scan(File.ReadAllText(Path.Combine(FrkContractTests.RepoRoot(), SpTriageFile)), SpTriageFile);
        Assert.Contains("#output_sqldba_org_sp_triage", v.IdentityTables);
        Assert.DoesNotContain("#output_sqldba_org_sp_triage_dbccloginfo", v.IdentityTables);
    }

    [Theory]
    [InlineData("CREATE TABLE #a (id int IDENTITY(1,1)); SET IDENTITY_INSERT #a ON;", 0)]
    [InlineData("CREATE TABLE #b (id int); SET IDENTITY_INSERT #b ON;", 1)]
    [InlineData("CREATE TABLE #c (x int); ALTER TABLE #c ADD id int IDENTITY(1,1); SET IDENTITY_INSERT #c ON;", 0)]
    [InlineData("CREATE TABLE #d (id int); SET IDENTITY_INSERT #d OFF;", 0)]
    public void Fixture_FindsExactlyTheOffenders(string sql, int expected)
    {
        Assert.Equal(expected, Offenders(Scan(sql, "fixture"), "fixture").Count());
    }
}
