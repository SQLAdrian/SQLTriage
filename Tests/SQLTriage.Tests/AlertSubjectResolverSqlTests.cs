/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Every SQL text the alert subject resolvers send (lane findings-name-the-object, 2026-10-14) parses with ScriptDom
/// (TSql160Parser, QUOTED_IDENTIFIER on, as SqlClient sends it) behind <see cref="SqlSessionSafety.DefaultPrefix"/>, and
/// holds only reading statements. STRUCTURE: every statement node in the tree is checked against an ALLOW list (SELECT
/// without INTO, DECLARE, IF, BEGIN...END, SET options, and EXEC of <c>sys.sp_executesql</c> only), so an INSERT, UPDATE,
/// DELETE, MERGE, any CREATE/ALTER/DROP, a SELECT INTO or an EXEC of anything else is red. The texts are enumerated
/// from the resolver's <c>const string</c> fields whose name contains "Sql", so a new resolver SQL is covered without an edit here.
///
/// <para>Limit: the body that <c>WaitObjectSql</c> builds for <c>sp_executesql</c> is a string, so ScriptDom sees a
/// literal, not statements. It is parsed here as rendered with a sample database name; that it reads only
/// <c>sys.partitions</c> live is exercised by AlertSubjectLiveTests.</para>
///
/// <para><b>The space allowance (lane framework-m1-stage-a1-alert-rows, ruling C1; THIS IS A SAFETY CHECK, reviewed line
/// by line).</b> The two space resolvers run the space alerts' own per-database loop, so the allow list also takes,
/// and ONLY in these shapes: DECLARE of a table variable; DECLARE CURSOR whose options include LOCAL; OPEN, FETCH,
/// CLOSE and DEALLOCATE of a cursor; WHILE; SET @variable; BEGIN TRY...BEGIN CATCH; and an INSERT whose target is a
/// TABLE VARIABLE, with no OUTPUT clause, whose source is <c>EXEC sys.sp_executesql</c> (schema-qualified). Every other
/// INSERT, UPDATE, DELETE, a GLOBAL cursor, THROW and EXEC of a string stay red, and
/// <see cref="TheAllowList_stillRefuses"/> proves each of those against this same checker.</para>
/// </summary>
public sealed class AlertSubjectResolverSqlTests
{
    private readonly ITestOutputHelper _out;
    public AlertSubjectResolverSqlTests(ITestOutputHelper output) => _out = output;

    public static IEnumerable<object[]> ResolverSql() => typeof(AlertSubjectResolver)
        .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.Contains("Sql", StringComparison.Ordinal))
        .Select(f => new object[] { f.Name });

    [Fact]
    public void TheEnumerationSeesEveryResolverSql()
    {
        var names = ResolverSql().Select(o => (string)o[0]).ToList();
        _out.WriteLine(string.Join(", ", names));
        Assert.Contains("DeadlockSql2017", names);
        Assert.Contains("DeadlockSqlPre2017", names);
        Assert.Contains("BlockingSql", names);
        Assert.Contains("WaitObjectSql", names);
        Assert.Contains("VlfSql", names);
        Assert.Contains("LogSpaceWorstSql", names);
        Assert.Contains("DataSpaceWorstSql", names);
    }

    [Theory]
    [MemberData(nameof(ResolverSql))]
    public void ResolverSql_parses_andHoldsNoDmlOrDdl(string field)
    {
        var sql = (string)typeof(AlertSubjectResolver).GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
        AssertReadOnly(field, SqlSessionSafety.DefaultPrefix + sql);
    }

    [Fact]
    public void TheDynamicBodyOfWaitObjectSql_parses_andHoldsNoDmlOrDdl()
    {
        // As the server renders it for a database named sqlt_load_shop: the statement text between N' and the closing quote.
        var body = "SELECT TOP (1) @db + N'.' + OBJECT_SCHEMA_NAME(p.object_id, @dbid) + N'.' + OBJECT_NAME(p.object_id, @dbid) AS object_name FROM "
                 + "[sqlt_load_shop].sys.partitions AS p WHERE p.hobt_id = @hobt;";
        Assert.Contains(body.Replace("'", "''").Split(" FROM ")[0], AlertSubjectResolver.WaitObjectSql);   // HARNESS: same text
        AssertReadOnly("WaitObjectSql (dynamic body)", body);
    }

    /// <summary>The body each space resolver builds for <c>sp_executesql</c>, rendered for a sample database: USE plus
    /// one SELECT, nothing else (a stricter list than the batch's).</summary>
    [Theory]
    [InlineData(nameof(AlertSubjectResolver.LogSpaceWorstSql), "type, physical_name")]   // K9 (A2 d1): physical_name keys each file to its own folder volume
    [InlineData(nameof(AlertSubjectResolver.DataSpaceWorstSql), "type, physical_name, name")]
    public void TheDynamicBodyOfTheSpaceSql_parses_andIsUseThenOneSelect(string field, string lastColumns)
    {
        var rest = "; SELECT DB_ID(), file_id, data_space_id, CAST(FILEPROPERTY(name, 'SpaceUsed') AS BIGINT), CAST(size AS BIGINT), "
                 + "max_size, growth, " + lastColumns + " FROM sys.database_files WHERE type IN (0,1) AND FILEPROPERTY(name, 'SpaceUsed') IS NOT NULL;";
        var constant = (string)typeof(AlertSubjectResolver).GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!;
        Assert.Contains("N'USE ' + QUOTENAME(@d) + N'" + rest.Replace("'", "''") + "'", constant);   // HARNESS: same text
        var (errors, statements, _) = Inspect("USE [sqlt_load_shop]" + rest);
        Assert.Empty(errors);
        Assert.Equal(new[] { "UseStatement", "SelectStatement" }, statements);
    }

    /// <summary>The allowance is narrow: each of these stays refused by the same checker the resolver SQL passes.</summary>
    [Theory]
    [InlineData("INSERT INTO dbo.T EXEC sys.sp_executesql @s;")]
    [InlineData("INSERT INTO #t EXEC sys.sp_executesql @s;")]
    [InlineData("INSERT INTO dbo.T VALUES (1);")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f SELECT object_id FROM sys.objects;")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f EXEC dbo.p;")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f EXEC sp_executesql @s;")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f OUTPUT inserted.a INTO dbo.T EXEC sys.sp_executesql @s;")]
    [InlineData("DECLARE @f TABLE(a INT); UPDATE @f SET a = 1;")]
    [InlineData("DECLARE @f TABLE(a INT); DELETE FROM @f;")]
    [InlineData("DECLARE c CURSOR GLOBAL FOR SELECT 1;")]
    [InlineData("DECLARE c CURSOR FOR SELECT 1;")]
    [InlineData("DECLARE @c CURSOR; SET @c = CURSOR GLOBAL FOR SELECT 1;")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f EXEC srv.master.sys.sp_executesql @s;")]
    [InlineData("DECLARE @f TABLE(a INT); INSERT INTO @f EXEC master.sys.sp_executesql @s;")]
    [InlineData("DECLARE @s NVARCHAR(100) = N'SELECT 1'; EXEC(@s);")]
    [InlineData("THROW 50000, N'x', 1;")]
    public void TheAllowList_stillRefuses(string sql)
    {
        var (errors, statements, bad) = Inspect(sql);
        Assert.True(errors.Count == 0, "HARNESS: the negative case must parse: " + string.Join("; ", errors));
        _out.WriteLine($"{sql} -> {string.Join(", ", statements)}; refused: {string.Join(", ", bad)}");
        Assert.NotEmpty(bad);
    }

    private void AssertReadOnly(string name, string sql)
    {
        var (errors, statements, bad) = Inspect(sql);
        Assert.True(errors.Count == 0, $"{name}: ScriptDom could not parse it: " + string.Join("; ", errors));
        Assert.True(statements.Count > 0, $"HARNESS: {name} parsed to no statements");
        _out.WriteLine($"{name}: {statements.Count} statements: {string.Join(", ", statements)}");
        Assert.True(bad.Count == 0, $"{name} holds statements outside the read-only allow list: {string.Join(", ", bad)}");
    }

    private static bool IsSysSpExecuteSql(ExecutableEntity? entity)
        => entity is ExecutableProcedureReference pr
           && string.Equals(pr.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase)
           && string.Equals(pr.ProcedureReference?.ProcedureReference?.Name?.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase)
           && pr.ProcedureReference?.ProcedureReference?.Name?.ServerIdentifier == null      // gate SQL-2: never through a linked server
           && pr.ProcedureReference?.ProcedureReference?.Name?.DatabaseIdentifier == null;

    /// <summary>Parses <paramref name="sql"/>; returns the parse errors, every statement node's type name, and the ones
    /// outside the allow list.</summary>
    private static (List<string> Errors, List<string> Statements, List<string> Bad) Inspect(string sql)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var script = parser.Parse(reader, out var errors);
        var errorText = errors.Select(e => $"line {e.Line} col {e.Column}: {e.Message}").ToList();
        var v = new StatementCollector();
        script.Accept(v);
        var bad = new List<string>();
        foreach (var s in v.Statements)
        {
            switch (s)
            {
                case SelectStatement sel when sel.Into == null:
                case DeclareVariableStatement:
                case IfStatement:
                case BeginEndBlockStatement:
                case SetTransactionIsolationLevelStatement:
                case PredicateSetStatement:
                case SetCommandStatement:
                case SetOnOffStatement:
                    break;
                case ExecuteStatement ex when ex.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference pr
                    && string.Equals(pr.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase):
                    break;
                // ── the space allowance (ruling C1): the space alerts' own per-database loop, nothing wider ──
                case DeclareTableVariableStatement:
                case DeclareCursorStatement dc when dc.CursorDefinition?.Options?.Any(o => o.OptionKind == CursorOptionKind.Local) == true:
                case OpenCursorStatement:
                case FetchCursorStatement:
                case CloseCursorStatement:
                case DeallocateCursorStatement:
                case WhileStatement:
                case SetVariableStatement { CursorDefinition: null }:   // gate SQL-1: SET @c = CURSOR ... is a cursor declaration
                case TryCatchStatement:
                    break;
                case InsertStatement ins when ins.InsertSpecification?.Target is VariableTableReference
                    && ins.InsertSpecification.OutputClause == null && ins.InsertSpecification.OutputIntoClause == null
                    && ins.InsertSpecification.InsertSource is ExecuteInsertSource eis && IsSysSpExecuteSql(eis.Execute?.ExecutableEntity):
                    break;
                default:
                    bad.Add(s.GetType().Name);
                    break;
            }
        }
        return (errorText, v.Statements.Select(s => s.GetType().Name).ToList(), bad);
    }

    private sealed class StatementCollector : TSqlFragmentVisitor
    {
        public readonly List<TSqlStatement> Statements = new();
        public override void Visit(TSqlStatement node) { Statements.Add(node); base.Visit(node); }
    }
}
