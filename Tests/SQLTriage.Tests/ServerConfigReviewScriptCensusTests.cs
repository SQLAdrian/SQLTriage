/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// THE INVARIANT (U1 of lane server-config-undo-tool, 2026-09-29): the shipped
/// <c>ConfigScripts\Review and Undo Last Apply.sql</c> NEVER CHANGES THE SERVER. Everything it
/// EXECUTES is read-only: SELECTs, single-<c>#</c> temp tables, and three allow-listed read procedures.
/// The undo statements it builds exist only as TEXT in its second grid; nothing runs them.
///
/// <para><b>INVARIANT A, TWO LAYERS, BOTH STRUCTURAL</b> (brief section 4e, U3/U4, 2026-09-30; it
/// replaces the statement-kind allow-list of 4b K3). Both layers read the ScriptDom syntax tree
/// (<see cref="TSql160Parser"/>, the parser SSMS and DacFx use). <b>Neither scans characters</b>, so
/// formatting, line breaks and comments cannot hide anything from either. There is no tripwire part.</para>
///
/// <para><b>(1) The TYPE layer.</b> One <c>Visit(TSqlFragment)</c> override collects
/// <c>node.GetType().Name</c> for EVERY fragment in the file and, recursively, in every string the file
/// executes. Every collected type must be on <see cref="ReadOnlyScriptCensus.AllowedNodeTypes"/>, a
/// reviewed list with a reason per entry. Anything not on it fails, whatever it does (default deny):
/// OUTPUT INTO, OPENQUERY, OPENROWSET, OPENDATASOURCE, NEXT VALUE FOR, RECONFIGURE, GRANT, KILL, USE,
/// BACKUP, WAITFOR, RAISERROR, EXECUTE AS, a table hint, a cursor, a transaction. The shipped script's
/// collected set must EQUAL the list, not merely sit inside it, because a reviewed-but-unused type is an
/// open door; the list's size is asserted beside it. Measured 2026-09-30 on the lane tip: 103 types, 100
/// in the file and 3 more only inside executed strings (ScriptDom 161.9142.1). A ScriptDom upgrade that
/// renames or splits a type turns this census RED (fail-closed), and every listed name must resolve to a
/// real ScriptDom fragment type on every profile.</para>
///
/// <para><b>(2) The VALUE layer</b>, for what a type cannot say: (a) a DBCC is TRACESTATUS only;
/// (b) no SELECT ... INTO at all; (c) every write target is a single-<c>#</c> temp name (starts
/// <c>#</c>, not <c>##</c>, no server, database or schema part): INSERT, UPDATE and DELETE targets BY
/// NAME, CREATE TABLE, DROP TABLE, and an OUTPUT INTO table if that type is ever admitted. An UPDATE or
/// DELETE that names an alias is refused, even an alias its own FROM binds to a #temp: a one-part target
/// can bind to a CTE or a table instead (final gate GF-1, 2026-09-30: proved live, compile only, a CTE
/// over msdb.dbo.sysoperators became the written table). And every table alias and every CTE name must be a
/// PLAIN ASCII name, <c>[A-Za-z_][A-Za-z0-9_]*</c> (stages NF-1 and NF-2, 2026-09-30), wherever it sits: SQL
/// Server binds a one-part <c>#x</c> write target to an alias or CTE of that name, not to the <c>#x</c> temp
/// table, so a name check alone passes a write to msdb; and it compares the names under the collation, so a
/// width-insensitive one folds a lookalike to <c>#</c>. Proved live, compile only, on NEW2022 with a <c>#x</c>
/// temp table present:
/// <c>UPDATE #x ... FROM msdb.dbo.sysoperators AS #x</c> compiled to a Clustered Index Update on
/// msdb.dbo.sysoperators, and the <c>DELETE</c> twin to a Clustered Index Delete; so did
/// <c>WITH #x AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE #x ...</c> and its <c>DELETE</c> twin, while
/// a plain <c>UPDATE #x</c> in the same session wrote the tempdb <c>#x</c>. Under NEW2022's
/// SQL_Latin1_General_CP1_CI_AS, an alias or CTE named with U+FF03 (the fullwidth number sign) then <c>x</c>
/// captured the <c>#x</c> target the same way (NF-2), so a test for the ASCII <c>#</c> is not enough. The Walker
/// refuses every other name (<c>Visit(TableReferenceWithAlias)</c>, every aliased row source, and
/// <c>Visit(CommonTableExpression)</c>) with one allow-list, so no lookalike has to be known in advance; the NF-1
/// and NF-2 rows of <c>The_census_refuses_each_server_changing_shape</c> prove each; (d) every EXEC names an
/// allow-listed procedure
/// by its written name, has no <c>AT</c> linked server and no <c>EXECUTE AS</c> context; an
/// <c>EXEC (N'...')</c> string must be all literal; and <c>sp_executesql</c> is read in ONE shape only:
/// its statement is the FIRST argument, positional or named <c>@stmt</c>, a string literal, and no later
/// argument is named <c>@stmt</c>. SQL Server runs the first argument whatever a later one is named
/// (final gate GF-2, proved live), so every other call shape is refused. Each executed string is parsed
/// and put through BOTH layers; (e) no user function: a function call with a call target is an XML read
/// method (<c>value</c>, <c>query</c>, <c>exist</c>) with a literal XQuery, and a table-valued function is
/// <c>sys.fn_trace_gettable</c> or an XML <c>.nodes()</c> with a literal XQuery. A literal that is only
/// SELECTed as a value (the undo lines) is not executed and is not parsed as a statement.</para>
///
/// <para><b>Residual, stated:</b> the value layer knows an XML method by its name and its literal
/// XQuery argument, so a user function or TVF named <c>value</c>, <c>query</c>, <c>exist</c> or
/// <c>nodes</c> and called with one string literal would pass (e). Built-in functions called without a
/// target are not listed by name; T-SQL cannot call a user scalar function without a schema. A server object
/// that ALREADY exists with a name that folds to <c>#x</c> (a synonym, say) is outside the script's syntax, so no
/// census of the script can see it: UNTESTED whether SQL Server would bind a one-part <c>#x</c> target to one.
/// The script cannot create one: <c>CREATE SYNONYM</c> is not on the reviewed list, so the type layer refuses it
/// (the CREATE SYNONYM row of <c>The_census_refuses_each_server_changing_shape</c>).</para>
///
/// <para>The shipped-file facts return early and report Passed, checking nothing, when the script is
/// absent, which is the COMMUNITY test build (<c>buildprofile.targets</c> removes <c>ConfigScripts\**</c>)
/// and a public tree. The census's own controls need no file and run on every profile.</para>
/// </summary>
public sealed partial class ServerConfigReviewScriptCensusTests
{

    // ── The census's own controls (no file needed, every profile) ───────────────────────────

    /// <summary>The allow-list's integrity: distinct, its size asserted, every name a real ScriptDom type.</summary>
    [Fact]
    public void The_type_allow_list_is_distinct_counted_and_names_real_ScriptDom_types()
    {
        var names = ReadOnlyScriptCensus.AllowedNodeTypes.Select(a => a.Type).ToList();
        Assert.Equal(ReadOnlyScriptCensus.AllowedNodeTypeCount, names.Count);
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ReadOnlyScriptCensus.AllowedNodeTypes, a => Assert.False(string.IsNullOrWhiteSpace(a.Why), a.Type + " has no reason"));

        var asm = typeof(TSqlFragment).Assembly;
        var notTypes = names.Where(n =>
            asm.GetType("Microsoft.SqlServer.TransactSql.ScriptDom." + n) is not { } t || !typeof(TSqlFragment).IsAssignableFrom(t)).ToList();
        Assert.True(notTypes.Count == 0, "allow-listed names that are not ScriptDom fragment types (a ScriptDom upgrade renamed them?): "
            + string.Join(", ", notTypes));
    }

    /// <summary>List integrity, the comparison itself: one reviewed-but-unused type is reported by name.</summary>
    [Fact]
    public void A_reviewed_but_unused_type_is_reported()
    {
        var census = new ReadOnlyScriptCensus();
        census.Check("SELECT 1 AS a;", "control");
        Assert.Empty(census.Violations);

        var unused = ReadOnlyScriptCensus.Unused(census.Types, census.Types.Append("WaitForStatement"));
        Assert.Equal(new[] { "WaitForStatement" }, unused);
        Assert.Empty(ReadOnlyScriptCensus.Unused(census.Types, census.Types));
    }

    /// <summary>
    /// (SQL, the layer that must refuse it). "type" = the type layer alone refuses it; "value" = the value
    /// layer alone does (its types are all reviewed); "both" = each layer refuses it on its own.
    /// </summary>
    public static IEnumerable<object[]> ServerChangingShapes => new[]
    {
        // The original controls (brief 4b K3).
        new object[] { "RECONFIGURE;", "type" },
        new object[] { "EXEC msdb.dbo.sp_update_operator @name = N'x', @email_address = N'y';", "value" },
        new object[] { "EXEC sp_configure N'show advanced options', 1;", "value" },
        new object[] { "UPDATE msdb.dbo.sysoperators SET email_address = N'x';", "value" },
        new object[] { "UPDATE o SET email_address = N'x' FROM msdb.dbo.sysoperators AS o;", "value" },
        new object[] { "DELETE FROM master.dbo.DBA_Configuration_Log;", "value" },
        new object[] { "INSERT master.dbo.Kept (a) VALUES (1);", "value" },
        new object[] { "SELECT 1 AS a INTO dbo.Kept;", "value" },
        new object[] { "SELECT 1 AS a INTO #kept;", "value" },
        new object[] { "CREATE TABLE dbo.Kept (a INT);", "value" },
        new object[] { "DROP TABLE dbo.Kept;", "value" },
        new object[] { "TRUNCATE TABLE #Out;", "type" },
        new object[] { "MERGE #a AS t USING #b AS s ON 1 = 0 WHEN NOT MATCHED THEN INSERT (x) VALUES (1);", "type" },
        new object[] { "EXEC (N'ALTER DATABASE [x] SET TRUSTWORTHY ON');", "type" },
        new object[] { "EXEC sp_executesql N'EXEC msdb.dbo.sp_update_job @job_name = N''j'';';", "value" },
        new object[] { "INSERT #t EXEC sp_executesql N'UPDATE msdb.dbo.sysjobs SET enabled = 0; SELECT 1;';", "value" },
        new object[] { "DECLARE @s NVARCHAR(100) = N'RECONFIGURE'; EXEC sp_executesql @s;", "value" },
        new object[] { "DECLARE @s NVARCHAR(100) = N'RECONFIGURE'; EXEC (@s);", "value" },
        new object[] { "DECLARE @p SYSNAME = N'sp_configure'; EXEC @p;", "value" },
        new object[] { "DBCC TRACEON(3604, -1);", "value" },
        new object[] { "GRANT VIEW SERVER STATE TO [x];", "type" },
        new object[] { "KILL 55;", "type" },
        new object[] { "USE msdb;", "type" },
        new object[] { "UPDATE STATISTICS dbo.t;", "type" },
        new object[] { "BACKUP DATABASE master TO DISK = N'x';", "type" },

        // Gate r2 (brief 4d) and critic fold 2 (brief 4e U3): the shapes a statement-kind list let through.
        new object[] { "INSERT #Out (SortKey) OUTPUT inserted.SortKey INTO msdb.dbo.Kept (a) VALUES (1);", "both" },
        new object[] { "UPDATE #Out SET SortKey = 1 OUTPUT deleted.SortKey INTO master.dbo.Kept (a);", "both" },
        new object[] { "DELETE #Out OUTPUT deleted.SortKey INTO master.dbo.Kept (a) WHERE 1 = 0;", "both" },
        new object[] { "INSERT #Out (SortKey) SELECT a FROM OPENQUERY([LOOPBACK], 'EXEC msdb.dbo.sp_update_operator @name = N''x'', @email_address = N''y''; SELECT 1 AS a');", "type" },
        new object[] { "SELECT a FROM OPENROWSET('MSOLEDBSQL', 'Server=(local);Trusted_Connection=yes;', 'EXEC msdb.dbo.sp_delete_job @job_name = N''x''; SELECT 1 AS a') AS r;", "type" },
        new object[] { "SELECT name FROM OPENDATASOURCE('MSOLEDBSQL', 'Data Source=(local);Integrated Security=SSPI').msdb.dbo.sysjobs;", "type" },
        new object[] { "CREATE TABLE ##g (a INT);", "value" },
        new object[] { "INSERT ##g (a) VALUES (1);", "value" },
        new object[] { "DROP TABLE ##g;", "value" },
        new object[] { "UPDATE ##g SET a = 2;", "value" },
        new object[] { "DELETE ##g;", "value" },
        new object[] { "SELECT 1 AS a INTO ##g2;", "value" },
        //   Lane undo-tool-followups C7 (2026-10-01): a single-# name with a server, database or schema part is not a local temp.
        new object[] { "CREATE TABLE tempdb.dbo.#x (a INT);", "value" },
        new object[] { "INSERT dbo.#x (a) VALUES (1);", "value" },
        new object[] { "DROP TABLE #a, dbo.#b;", "value" },
        new object[] { "DECLARE @n BIGINT; SELECT @n = NEXT VALUE FOR master.dbo.SomeSeq;", "type" },
        new object[] { "DBCC FREEPROCCACHE;", "value" },
        new object[] { "DBCC DROPCLEANBUFFERS;", "value" },
        new object[] { "EXEC (N'SELECT 1') AT [LOOPBACK];", "value" },
        new object[] { "INSERT #Out (SortKey) EXEC ('SELECT 1') AT [LOOPBACK];", "value" },
        new object[] { "SELECT dbo.fn_x(1) AS x;", "value" },
        new object[] { "SELECT master.dbo.fn_x(1) AS x;", "value" },
        new object[] { "SELECT * FROM dbo.tvf(1) AS t;", "value" },
        new object[] { "INSERT #Out (SortKey) SELECT x FROM master.dbo.tvf_Writes(1) AS t;", "value" },
        new object[] { "EXEC master.sys.xp_instance_regwrite N'HKEY_LOCAL_MACHINE', N'x', N'y', N'REG_SZ', N'z';", "value" },
        new object[] { "EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'x', N'y';", "value" },
        new object[] { "EXECUTE AS LOGIN = N'sa';", "type" },
        new object[] { "RAISERROR(N'x', 10, 1) WITH LOG;", "type" },
        new object[] { "WAITFOR DELAY '00:10:00';", "type" },
        new object[] { "SELECT TOP (1) 1 AS a FROM msdb.dbo.sysoperators WITH (UPDLOCK);", "type" },

        // Final gate (2026-09-30). GF-1: an UPDATE or DELETE target must be a single-# temp BY NAME. An alias is
        // refused, even one bound to a #temp, because a one-part target can bind outside that FROM (the first
        // row compiled live to a Clustered Index Update on msdb.dbo.sysoperators). The DELETE rows are its twins.
        new object[] { ";WITH o AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE o SET enabled = 0 FROM (SELECT 1 AS a FROM #Out AS o) AS d;", "value" },
        new object[] { "UPDATE spt_values SET number = number FROM (SELECT 1 AS a FROM #Out AS spt_values) AS d;", "value" },
        new object[] { ";WITH o AS (SELECT * FROM msdb.dbo.sysoperators) DELETE o FROM (SELECT 1 AS a FROM #Out AS o) AS d;", "value" },
        new object[] { "DELETE spt_values FROM (SELECT 1 AS a FROM #Out AS spt_values) AS d;", "value" },
        new object[] { "UPDATE v SET a = 3 FROM #t AS v;", "value" },
        new object[] { "DELETE v FROM #t AS v;", "value" },
        // GF-2: SQL Server runs sp_executesql's FIRST argument. Only that shape is read; every other is refused.
        new object[] { "EXEC sp_executesql N'EXEC msdb.dbo.sp_update_operator @name = N''x'', @email_address = N''y'';', N'@stmt NVARCHAR(10)', @stmt = N'SELECT 1';", "value" },
        new object[] { "EXEC sp_executesql N'SELECT 1 AS a', N'@stmt NVARCHAR(10)', @stmt = N'SELECT 2 AS b';", "value" },
        new object[] { "EXEC sp_executesql @params = N'', @stmt = N'SELECT 1 AS a';", "value" },
        new object[] { "DECLARE @s NVARCHAR(100) = N'SELECT 1 AS a'; EXEC sp_executesql @stmt = @s;", "value" },
        new object[] { "EXEC sp_executesql;", "value" },
        new object[] { "EXEC sp_executesql @params = N'';", "value" },

        // Stage NF-1 (2026-09-30): a one-part '#x' target binds to an alias or CTE NAMED '#x' before the #x temp
        // table. The first two rows and the first CTE row were proved live (compile only, NEW2022, a #x temp table
        // present): each wrote msdb.dbo.sysoperators. The value layer refuses the NAME wherever it appears.
        new object[] { "UPDATE #x SET enabled = 0 FROM msdb.dbo.sysoperators AS #x;", "value" },
        new object[] { "DELETE #x FROM msdb.dbo.sysoperators AS #x;", "value" },
        new object[] { "UPDATE #x SET enabled = 0 FROM msdb.dbo.sysoperators #x;", "value" },
        new object[] { "UPDATE [#x] SET enabled = 0 FROM msdb.dbo.sysoperators AS [#x];", "value" },
        new object[] { "UPDATE #x SET enabled = 0 FROM #t AS t JOIN msdb.dbo.sysoperators AS #x ON 1 = 1;", "value" },
        new object[] { "WITH #x AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE #x SET enabled = 0;", "value" },
        new object[] { "WITH #x AS (SELECT * FROM msdb.dbo.sysoperators) DELETE #x;", "value" },
        new object[] { "WITH #x AS (SELECT name FROM msdb.dbo.sysoperators) INSERT #x (name) VALUES (N'x');", "value" },
        new object[] { "WITH [#x] AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE [#x] SET enabled = 0;", "value" },
        //   The same binding family: every aliased row source. The derived table is updatable; the VALUES list, the
        //   .nodes() TVF and OPENJSON are not, and are refused anyway because the census reads the NAME (fail-closed).
        new object[] { "UPDATE #x SET enabled = 0 FROM (SELECT * FROM msdb.dbo.sysoperators) AS #x;", "value" },
        new object[] { "UPDATE #x SET a = 1 FROM (VALUES (1)) AS #x(a);", "value" },
        new object[] { "SELECT 1 AS a FROM (SELECT CAST(N'<e/>' AS XML) AS xm) AS x CROSS APPLY x.xm.nodes('/e') AS #n(c);", "value" },
        new object[] { "UPDATE #x SET a = 1 FROM OPENJSON(N'[]') WITH (a INT) AS #x;", "both" },
        new object[] { "MERGE #a AS t USING msdb.dbo.sysoperators AS #s ON 1 = 0 WHEN NOT MATCHED THEN INSERT (x) VALUES (1);", "both" },
        //   And inside the strings the script executes (the census's recursion reuses the same Walker).
        new object[] { "EXEC sp_executesql N'UPDATE #x SET enabled = 0 FROM msdb.dbo.sysoperators AS #x;';", "value" },
        new object[] { "INSERT #t EXEC (N'WITH #x AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE #x SET enabled = 0; SELECT 1 AS a;');", "value" },

        // Stage NF-2 (2026-09-30): the collation folds U+FF03 (fullwidth number sign) to '#'. The three U+FF03 rows were
        // proved live (compile only, NEW2022, SQL_Latin1_General_CP1_CI_AS, a #x temp table present): each wrote
        // msdb.dbo.sysoperators. The zero-width-space (U+200B) row is UNTESTED live; the allow-list refuses it either way.
        // Written as \u escapes, never as the characters themselves, so a reader and a diff can see them.
        new object[] { "UPDATE #x SET enabled = 0 FROM msdb.dbo.sysoperators AS [\uFF03x];", "value" },
        new object[] { "DELETE #x FROM msdb.dbo.sysoperators AS [\uFF03x];", "value" },
        new object[] { "WITH [\uFF03x] AS (SELECT * FROM msdb.dbo.sysoperators) UPDATE #x SET enabled = 0;", "value" },
        new object[] { "UPDATE #x SET enabled = 0 FROM msdb.dbo.sysoperators AS [\u200B#x];", "value" },
        //   The residual's other half: the script cannot CREATE an object whose name folds to #x (type layer).
        new object[] { "CREATE SYNONYM [\uFF03x] FOR msdb.dbo.sysoperators;", "type" },
    };

    [Theory]
    [MemberData(nameof(ServerChangingShapes))]
    public void The_census_refuses_each_server_changing_shape(string sql, string layer)
    {
        var census = new ReadOnlyScriptCensus();
        census.Check(sql, "control");
        Assert.True(census.Violations.Count > 0, "the census let a server-changing statement through: " + sql);

        // Each layer is proved on its own, so one layer can never quietly carry the other.
        if (layer is "type" or "both")
            Assert.True(census.TypeViolations > 0, "the TYPE layer did not refuse: " + sql + "\n  " + string.Join("\n  ", census.Violations));
        if (layer is "value" or "both")
            Assert.True(census.ValueViolations > 0, "the VALUE layer did not refuse: " + sql + "\n  " + string.Join("\n  ", census.Violations));
        if (layer is "value")
            Assert.True(census.TypeViolations == 0, "expected every type in this control to be reviewed, so the VALUE layer alone decides: " + sql
                + "\n  " + string.Join("\n  ", census.Violations));
    }

    [Fact]
    public void The_census_accepts_the_read_only_shapes_the_script_uses()
    {
        const string sql = @"
SET NOCOUNT ON;
DECLARE @x INT = 1, @s NVARCHAR(30), @xml XML;
IF OBJECT_ID('tempdb..#t') IS NOT NULL DROP TABLE #t;
CREATE TABLE #t (a INT);
INSERT #t VALUES (1);
UPDATE #t SET a = 2;
UPDATE #t SET a = 3 FROM #t WHERE #t.a = 2;
DELETE #t WHERE a = 1;
INSERT #t EXEC sp_executesql N'SELECT @a = 1', N'@a INT OUTPUT', @a = @x OUTPUT;
INSERT #t EXEC sp_executesql @stmt = N'SELECT 1';
INSERT #t EXEC (N'DBCC TRACESTATUS(-1) WITH NO_INFOMSGS');
INSERT #t EXEC master.sys.xp_readerrorlog 0, 1, NULL, NULL, @s, @s, N'asc';
INSERT #t EXEC master.sys.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'Software\x', N'y';
;WITH c AS (SELECT a FROM #t) INSERT #t (a) SELECT a FROM c;
IF @x = 1 BEGIN SELECT @x = a FROM #t; END ELSE SET @x = 0;
WHILE @x < 3 SET @x += 1;
BEGIN TRY SELECT 1 AS one; END TRY BEGIN CATCH END CATCH
SELECT N'EXEC msdb.dbo.sp_update_operator @name = N''x''; RECONFIGURE;' AS UndoTextOnly;
SELECT x.xm.value('(/e/@id)[1]', 'int') AS id FROM (SELECT @xml AS xm) AS x CROSS APPLY x.xm.nodes('/e') AS n(c);
SELECT t.TextData FROM sys.fn_trace_gettable(N'x.trc', DEFAULT) AS t;
DROP TABLE #t;
RETURN;";
        var census = new ReadOnlyScriptCensus();
        census.Check(sql, "control");
        Assert.True(census.Violations.Count == 0, "a read-only shape was refused:\n  " + string.Join("\n  ", census.Violations));
        Assert.Equal(2, census.ExecutedLiterals);
        Assert.Equal(1, census.StringListExecs);
        Assert.Equal(1, census.Dbccs);
        Assert.Equal(1, census.TargetedCalls);
        Assert.Equal(2, census.TableFunctions);
    }
}

/// <summary>
/// The two-layer read-only census behind <see cref="ServerConfigReviewScriptCensusTests"/>. Both layers
/// read the ScriptDom tree (structure), never characters.
/// </summary>
internal sealed class ReadOnlyScriptCensus
{
    /// <summary>The procedures the review may EXEC, as written in the script (brief section 4b, K3).</summary>
    internal static readonly string[] AllowedProcedures =
    {
        "sp_executesql", "master.sys.xp_readerrorlog", "master.sys.xp_instance_regread",
    };

    /// <summary>The XML data type's read methods (value layer (e)). <c>modify</c> is not one.</summary>
    private static readonly string[] XmlReadMethods = { "value", "query", "exist" };

    /// <summary>
    /// THE TYPE LAYER'S REVIEWED LIST: every ScriptDom node type the review script and the strings it
    /// executes may contain, each with why it cannot change the server. The shipped script's collected
    /// set must EQUAL this list. Widening it is a reviewed change: add the entry with its reason, raise
    /// <see cref="AllowedNodeTypeCount"/> in the same commit, and admit only an expression, predicate or
    /// read construct (brief 4e U4). A type whose job is a write is admitted only when the value layer
    /// checks its target.
    /// </summary>
    internal static readonly (string Type, string Why)[] AllowedNodeTypes =
    {
        // Script structure, declarations, control flow: session-local, change nothing on the server.
        ("TSqlScript", "the parse root"),
        ("TSqlBatch", "a GO-separated batch"),
        ("StatementList", "a list of statements inside a block"),
        ("BeginEndBlockStatement", "BEGIN ... END grouping"),
        ("IfStatement", "control flow"),
        ("WhileStatement", "control flow"),
        ("TryCatchStatement", "error handling"),
        ("ReturnStatement", "control flow"),
        ("DeclareVariableStatement", "a local variable"),
        ("DeclareVariableElement", "one local variable"),
        ("SetVariableStatement", "assigns a local variable"),
        ("PredicateSetStatement", "SET NOCOUNT / ANSI_NULLS / QUOTED_IDENTIFIER: session options only"),

        // Writes, admitted ONLY because the value layer checks every target is a single-# temp table.
        ("CreateTableStatement", "value layer (c): single-# temp only"),
        ("TableDefinition", "the column list of a #temp CREATE TABLE"),
        ("ColumnDefinition", "a #temp column"),
        ("NullableConstraintDefinition", "NULL / NOT NULL on a #temp column"),
        ("DropTableStatement", "value layer (c): single-# temp only"),
        ("InsertStatement", "value layer (c): single-# temp target only"),
        ("InsertSpecification", "the body of a checked INSERT"),
        ("ValuesInsertSource", "INSERT ... VALUES into a checked target"),
        ("RowValue", "one VALUES row"),
        ("SelectInsertSource", "INSERT ... SELECT into a checked target"),
        ("ExecuteInsertSource", "INSERT ... EXEC into a checked target; the EXEC is value layer (d)"),
        ("UpdateStatement", "value layer (c): single-# temp target by name, never an alias; every alias and CTE name must be a plain ASCII name"),
        ("UpdateSpecification", "the body of a checked UPDATE"),
        ("AssignmentSetClause", "SET col = expr in a checked UPDATE"),
        ("DeleteStatement", "value layer (c): single-# temp target by name, never an alias; every alias and CTE name must be a plain ASCII name"),
        ("DeleteSpecification", "the body of a checked DELETE"),

        // EXEC, admitted ONLY because value layer (d) checks the procedure, AT and EXECUTE AS.
        ("ExecuteStatement", "a bare EXEC; its ExecuteSpecification is value layer (d)"),
        ("ExecuteSpecification", "value layer (d): allow-listed read procedure, no AT, no EXECUTE AS"),
        ("ExecutableProcedureReference", "the procedure an EXEC names; value layer (d)"),
        ("ExecutableStringList", "EXEC (N'...'): all-literal only, parsed through both layers"),
        ("ExecuteParameter", "an argument to an allow-listed read procedure"),
        ("ProcedureReference", "the written procedure name; value layer (d)"),
        ("ProcedureReferenceName", "wraps the written procedure name; value layer (d)"),

        // DBCC, admitted ONLY because value layer (a) allows TRACESTATUS alone.
        ("DbccStatement", "value layer (a): TRACESTATUS only"),
        ("DbccOption", "WITH NO_INFOMSGS on the TRACESTATUS read"),
        ("DbccNamedLiteral", "the TRACESTATUS argument"),

        // Queries: read-only row sources and clauses. SELECT ... INTO is value layer (b).
        ("SelectStatement", "a query; value layer (b) refuses INTO"),
        ("QuerySpecification", "SELECT ... FROM ... WHERE"),
        ("BinaryQueryExpression", "UNION of reads"),
        ("SelectScalarExpression", "a select-list column"),
        ("SelectSetVariable", "SELECT @v = ...: assigns a local variable"),
        ("SelectStarExpression", "SELECT *"),
        ("FromClause", "a read's row sources"),
        ("WhereClause", "a filter"),
        ("GroupByClause", "grouping"),
        ("ExpressionGroupingSpecification", "one grouping key"),
        ("OrderByClause", "ordering"),
        ("ExpressionWithSortOrder", "one ordering key"),
        ("TopRowFilter", "TOP (n)"),
        ("OverClause", "a window for ROW_NUMBER / aggregates"),
        ("NamedTableReference", "a table or view read by name (writes to it are value layer (c); its alias must be a plain ASCII name)"),
        ("QualifiedJoin", "JOIN ... ON"),
        ("UnqualifiedJoin", "CROSS/OUTER APPLY or CROSS JOIN"),
        ("QueryDerivedTable", "a subquery in FROM; value layer (c): its alias must be a plain ASCII name"),
        ("InlineDerivedTable", "a VALUES list in FROM; value layer (c): its alias must be a plain ASCII name"),
        ("SchemaObjectFunctionTableReference", "value layer (e): sys.fn_trace_gettable or XML .nodes() only; (c): alias a plain ASCII name"),
        ("CommonTableExpression", "a CTE (a read); value layer (c): its name must be a plain ASCII name"),
        ("WithCtesAndXmlNamespaces", "the WITH that holds CTEs"),
        ("XmlForClause", "FOR XML: shapes result text"),
        ("XmlForClauseOption", "a FOR XML option"),
        ("ScalarSubquery", "a read used as a value"),

        // Expressions and predicates: compute values, change nothing.
        ("BinaryExpression", "arithmetic or string concatenation"),
        ("UnaryExpression", "unary minus"),
        ("ParenthesisExpression", "grouping"),
        ("ColumnReferenceExpression", "a column read"),
        ("VariableReference", "a local variable read"),
        ("GlobalVariableExpression", "@@SERVERNAME and the like: a read"),
        ("FunctionCall", "value layer (e): built-in, or an XML read method on a call target"),
        ("LeftFunctionCall", "LEFT()"),
        ("CastCall", "CAST()"),
        ("ConvertCall", "CONVERT()"),
        ("NullIfExpression", "NULLIF()"),
        ("SearchedCaseExpression", "CASE WHEN ..."),
        ("SearchedWhenClause", "one WHEN of a searched CASE"),
        ("SimpleCaseExpression", "CASE x WHEN ..."),
        ("SimpleWhenClause", "one WHEN of a simple CASE"),
        ("IdentifierOrValueExpression", "a column alias"),
        ("ExpressionCallTarget", "the (expr) an XML method is called on; value layer (e)"),
        ("MultiPartIdentifierCallTarget", "the column an XML method is called on; value layer (e)"),
        ("BooleanBinaryExpression", "AND / OR"),
        ("BooleanComparisonExpression", "= < > and the rest"),
        ("BooleanIsNullExpression", "IS [NOT] NULL"),
        ("BooleanNotExpression", "NOT"),
        ("BooleanParenthesisExpression", "grouping"),
        ("BooleanTernaryExpression", "BETWEEN"),
        ("ExistsPredicate", "EXISTS (a read)"),
        ("InPredicate", "IN (...)"),
        ("LikePredicate", "LIKE"),

        // Literals, names and types.
        ("StringLiteral", "text; an undo line held as text is never executed"),
        ("IntegerLiteral", "a number"),
        ("NumericLiteral", "a number"),
        ("BinaryLiteral", "0x... value"),
        ("NullLiteral", "NULL"),
        ("DefaultLiteral", "DEFAULT as an argument"),
        ("MaxLiteral", "MAX in NVARCHAR(MAX)"),
        ("Identifier", "a name"),
        ("MultiPartIdentifier", "a dotted name"),
        ("SchemaObjectName", "an object name (checked wherever it is a write target)"),
        ("SqlDataTypeReference", "a built-in data type"),
        ("UserDataTypeReference", "SYSNAME and the like"),
        ("XmlDataTypeReference", "the XML data type"),
    };

    /// <summary>
    /// The size of <see cref="AllowedNodeTypes"/>, asserted beside it: measured 2026-09-30 from the
    /// shipped script at the lane's S1b-a stage (brief 4e U3 says re-measure, never copy). A change
    /// to the list is a change to this number in the same commit.
    /// </summary>
    internal const int AllowedNodeTypeCount = 103;

    private static readonly HashSet<string> Allowed = new(AllowedNodeTypes.Select(a => a.Type), StringComparer.Ordinal);

    public List<string> Violations { get; } = new();

    /// <summary>Every fragment type collected, over the file and every executed string.</summary>
    public SortedSet<string> Types { get; } = new(StringComparer.Ordinal);

    public int TypeViolations { get; private set; }
    public int ValueViolations { get; private set; }
    public int Statements { get; private set; }
    public int InsertExecs { get; private set; }
    public int ExecutedLiterals { get; private set; }
    public int StringListExecs { get; private set; }
    public int WriteTargets { get; private set; }
    public int Dbccs { get; private set; }
    public int TargetedCalls { get; private set; }
    public int TableFunctions { get; private set; }

    /// <summary>Allow-listed types that were never seen: each is an open door (the equality half).</summary>
    internal static List<string> Unused(IEnumerable<string> seen, IEnumerable<string> allowed)
    {
        var s = new HashSet<string>(seen, StringComparer.Ordinal);
        return allowed.Where(a => !s.Contains(a)).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToList();
    }

    public void Check(string sql, string where)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out IList<ParseError> errors);
        if (errors.Count > 0)
        {
            ValueViolations++;
            Violations.Add($"{where}: does not parse ({errors.Count} error(s); first at line {errors[0].Line}: {errors[0].Message}), so it cannot be proved read-only");
            return;
        }
        fragment.Accept(new Walker(this, where));
    }

    /// <summary>
    /// A single-# temp name: starts '#', not '##', and has no server, database or schema part. THE one predicate
    /// for "a local temp object": this census and the operator probe (ServerConfigOperatorProbe.IsTempOnly and
    /// IsTempProcedureDdl) both call it, never a copy (generation rule 2a). Pinned by the '##g' and qualified-name
    /// rows of The_census_refuses_each_server_changing_shape here, and in the probe by
    /// ServerConfigOperatorProbeTests.IsTempOnly_refuses_anything_but_a_single_hash_local_temp.
    /// </summary>
    internal static bool IsLocalTemp(SchemaObjectName? name) =>
        name?.BaseIdentifier?.Value is { } v && v.StartsWith('#') && !v.StartsWith("##", StringComparison.Ordinal)
        && name.ServerIdentifier is null && name.DatabaseIdentifier is null && name.SchemaIdentifier is null;

    private static string Written(SchemaObjectName name) =>
        string.Join(".", name.Identifiers.Select(i => i.Value));

    /// <summary>
    /// An UPDATE or DELETE target is safe ONLY when it IS a single-# temp table BY NAME. The rule that also
    /// accepted an alias its own FROM binds to a #temp was DELETED at the final gate (GF-1, 2026-09-30): a
    /// one-part target can bind to a CTE or a table rather than that alias, and SQL Server then writes there.
    /// </summary>
    private static bool TargetIsLocalTemp(TableReference? target) =>
        target is NamedTableReference named && IsLocalTemp(named.SchemaObject);

    private sealed class Walker : TSqlFragmentVisitor
    {
        private readonly ReadOnlyScriptCensus _c;
        private readonly string _where;
        private readonly HashSet<string> _typeRefused = new(StringComparer.Ordinal);

        public Walker(ReadOnlyScriptCensus census, string where) { _c = census; _where = where; }

        private void RefuseValue(TSqlFragment node, string why)
        {
            _c.ValueViolations++;
            _c.Violations.Add($"{_where}, line {node.StartLine}: {why}");
        }

        // ── (1) THE TYPE LAYER. VisitBaseType is on (the default), so this runs for EVERY fragment,
        // whatever more specific Visit overload also runs for it below.
        public override void Visit(TSqlFragment node)
        {
            var name = node.GetType().Name;
            _c.Types.Add(name);
            if (Allowed.Contains(name) || !_typeRefused.Add(name)) return;
            _c.TypeViolations++;
            _c.Violations.Add($"{_where}, line {node.StartLine}: node type {name} is not on the reviewed allow-list (AllowedNodeTypes)");
        }

        // ── (2) THE VALUE LAYER.

        public override void Visit(TSqlStatement node) => _c.Statements++;

        // (a)
        public override void Visit(DbccStatement node)
        {
            _c.Dbccs++;
            if (node.Command != DbccCommand.TraceStatus) RefuseValue(node, "DBCC " + node.Command + " (only TRACESTATUS reads)");
        }

        // (b)
        public override void Visit(SelectStatement node)
        {
            if (node.Into is not null) RefuseValue(node, "SELECT ... INTO " + Written(node.Into));
        }

        // (c)
        public override void Visit(CreateTableStatement node)
        {
            _c.WriteTargets++;
            if (!IsLocalTemp(node.SchemaObjectName)) RefuseValue(node, "CREATE TABLE of " + Written(node.SchemaObjectName) + ", not a single-# temp table");
        }

        public override void Visit(DropTableStatement node)
        {
            foreach (var o in node.Objects)
            {
                _c.WriteTargets++;
                if (!IsLocalTemp(o)) RefuseValue(node, "DROP TABLE of " + Written(o) + ", not a single-# temp table");
            }
        }

        public override void Visit(InsertSpecification node)
        {
            _c.WriteTargets++;
            if (!(node.Target is NamedTableReference t && IsLocalTemp(t.SchemaObject)))
                RefuseValue(node, "INSERT whose target is not a single-# temp table");
        }

        public override void Visit(UpdateSpecification node)
        {
            _c.WriteTargets++;
            if (!TargetIsLocalTemp(node.Target))
                RefuseValue(node, "UPDATE whose target is not a single-# temp table by name (an alias is refused)");
        }

        public override void Visit(DeleteSpecification node)
        {
            _c.WriteTargets++;
            if (!TargetIsLocalTemp(node.Target))
                RefuseValue(node, "DELETE whose target is not a single-# temp table by name (an alias is refused)");
        }

        // (c), stages NF-1 and NF-2 (2026-09-30): a one-part '#x' write target binds to an alias or a CTE NAMED '#x'
        // before the #x temp table (proved live, compile only, on NEW2022: both wrote msdb.dbo.sysoperators). So a
        // row-source alias or CTE name must be a plain ASCII name, in any scope. SQL Server compares names under the
        // database collation, and a width-insensitive one (SQL_Latin1_General_CP1_CI_AS, NEW2022's master) folds
        // U+FF03 to '#': proved live (NF-1 probe D), [U+FF03 x] captured a one-part #x write target. An allow-list,
        // not a '#' test, so no lookalike or ignorable character has to be known in advance. TableReferenceWithAlias
        // is the base of every aliased row source (named table, derived table, VALUES, TVF, OPENJSON, ...); ScriptDom
        // visits it for each of them (VisitBaseType). Proved by the NF-1 and NF-2 rows of
        // The_census_refuses_each_server_changing_shape.
        private static readonly System.Text.RegularExpressions.Regex PlainName =
            new(@"^[A-Za-z_][A-Za-z0-9_]*\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public override void Visit(TableReferenceWithAlias node)
        {
            if (node.Alias?.Value is { } a && !PlainName.IsMatch(a))
                RefuseValue(node, "table alias " + a + " is not a plain ASCII name: '#x', or a character a collation folds to '#', binds a one-part write target to the aliased table, not a #temp");
        }

        public override void Visit(CommonTableExpression node)
        {
            if (node.ExpressionName?.Value is { } n && !PlainName.IsMatch(n))
                RefuseValue(node, "CTE named " + n + " is not a plain ASCII name: a one-part write target of a name that folds to it binds to the CTE, not a #temp");
        }

        public override void Visit(OutputIntoClause node)
        {
            _c.WriteTargets++;
            if (!(node.IntoTable is NamedTableReference t && IsLocalTemp(t.SchemaObject)))
                RefuseValue(node, "OUTPUT ... INTO a table that is not a single-# temp table");
        }

        // (e)
        public override void Visit(FunctionCall node)
        {
            if (node.CallTarget is null) return;   // a built-in: T-SQL cannot call a user scalar function without a schema
            _c.TargetedCalls++;
            var method = node.FunctionName?.Value ?? "";
            if (!XmlReadMethods.Contains(method, StringComparer.OrdinalIgnoreCase)
                || node.Parameters.FirstOrDefault() is not StringLiteral)
                RefuseValue(node, "call of " + node.CallTarget.GetType().Name + " ." + method
                    + "(): a user function, or a method that is not an XML read with a literal XQuery");
        }

        public override void Visit(SchemaObjectFunctionTableReference node)
        {
            _c.TableFunctions++;
            var written = Written(node.SchemaObject);
            var isTraceRead = string.Equals(written, "sys.fn_trace_gettable", StringComparison.OrdinalIgnoreCase);
            var isXmlNodes = string.Equals(node.SchemaObject.BaseIdentifier?.Value, "nodes", StringComparison.OrdinalIgnoreCase)
                && node.SchemaObject.ServerIdentifier is null
                && node.Parameters.Count == 1 && node.Parameters[0] is StringLiteral;
            if (!isTraceRead && !isXmlNodes)
                RefuseValue(node, "table-valued function " + written + " is not sys.fn_trace_gettable or an XML .nodes() read");
        }

        public override void Visit(ExecuteInsertSource node) => _c.InsertExecs++;

        // (d) Every EXEC, bare or INSERT ... EXEC.
        public override void Visit(ExecuteSpecification node)
        {
            if (node.LinkedServer is not null) RefuseValue(node, "EXEC ... AT [" + node.LinkedServer.Value + "] runs on another server");
            if (node.ExecuteContext is not null) RefuseValue(node, "EXEC ... WITH EXECUTE AS changes the security context");

            switch (node.ExecutableEntity)
            {
                case ExecutableProcedureReference proc:
                {
                    var name = proc.ProcedureReference?.ProcedureReference?.Name;
                    if (name is null)
                    {
                        RefuseValue(node, "EXEC of a procedure named by a variable cannot be proved read-only");
                        return;
                    }
                    var written = Written(name);
                    if (!AllowedProcedures.Contains(written, StringComparer.OrdinalIgnoreCase))
                    {
                        RefuseValue(node, "EXEC " + written + " is not an allow-listed read procedure");
                        return;
                    }
                    if (!string.Equals(written, "sp_executesql", StringComparison.OrdinalIgnoreCase)) return;

                    // SQL Server runs the FIRST argument as the statement, whatever a later one is named
                    // (final gate GF-2, 2026-09-30, proved live on NEW2022 and OLD2017). So ONE shape is read:
                    // the first argument, positional or named @stmt, a string literal, and no later argument
                    // named @stmt. Every other shape is refused, never interpreted.
                    var first = proc.Parameters.FirstOrDefault();
                    var firstIsStatement = first is not null
                        && (first.Variable is null || string.Equals(first.Variable.Name, "@stmt", StringComparison.OrdinalIgnoreCase));
                    var laterStatement = proc.Parameters.Skip(1).Any(p =>
                        string.Equals(p.Variable?.Name, "@stmt", StringComparison.OrdinalIgnoreCase));
                    if (firstIsStatement && !laterStatement && first?.ParameterValue is StringLiteral literal)
                    {
                        _c.ExecutedLiterals++;
                        _c.Check(literal.Value, $"{_where} > sp_executesql literal at line {node.StartLine}");
                    }
                    else
                    {
                        RefuseValue(node, "sp_executesql must pass its statement FIRST (positional or @stmt) as a string literal and name "
                            + "no later argument @stmt; any other call shape cannot be proved read-only");
                    }
                    return;
                }
                case ExecutableStringList list:
                    if (list.Strings.All(s => s is StringLiteral))
                    {
                        _c.StringListExecs++;
                        _c.Check(string.Concat(list.Strings.Cast<StringLiteral>().Select(s => s.Value)),
                                 $"{_where} > EXEC (string) at line {node.StartLine}");
                    }
                    else
                    {
                        RefuseValue(node, "EXEC of a string built from a variable cannot be proved read-only");
                    }
                    return;
                default:
                    RefuseValue(node, "EXEC of " + node.ExecutableEntity?.GetType().Name + " is not on the read-only allow-list");
                    return;
            }
        }
    }
}
