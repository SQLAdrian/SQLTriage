/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8m, the Full Diagnostics clean-up (C9.4; lane service-first-u8-stage2b ruling R6; paper brief
    /// U8-dd-safety.md:1286; critics B-12, C-09, C-10), driven the way the page drives it: BeginAsync before the
    /// server's first script, the run creates procedures, DisposeAsync in the finally. "A SECOND connection" = a second
    /// openMaster call; "@name bound" = the recorded command's parameters. The live proof is
    /// FullDiagnosticsLiveTests.Cleanup_drops_only_what_this_run_created (gate, AG2).
    /// </summary>
    public class DiagnosticProcedureCleanupTests : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "fulldiag-cleanup-" + Guid.NewGuid().ToString("N"));
        public DiagnosticProcedureCleanupTests() => Directory.CreateDirectory(_tempDir);
        public void Dispose() { try { Directory.Delete(_tempDir, true); } catch { } }

        private static IReadOnlyList<ScriptDisclosure> Disclosure() => new[]
        {
            RawDiagnosticsDisclosure.Analyse("x.sql",
                "CREATE PROCEDURE dbo.A AS SELECT 1;\nGO\nCREATE PROCEDURE dbo.B AS SELECT 1;\nGO\n"
                + "CREATE FUNCTION dbo.F() RETURNS INT AS BEGIN RETURN 1 END;\nGO\nCREATE TABLE dbo.T (i INT);\n", null),
        };

        private static Task<DiagnosticProcedureCleanup> Begin(CleanupServer s, bool ticked, CancellationToken ct, DdlJournal? journal = null,
            IReadOnlyList<ScriptDisclosure>? disclosure = null) =>
            DiagnosticProcedureCleanup.BeginAsync(s.Open, s.Name, disclosure ?? Disclosure(), ticked, journal, NullLogger.Instance, ct);

        [Fact]
        public async Task Ticked_drops_only_what_this_run_created_on_a_second_connection_with_the_name_bound()
        {
            using var audit = new AuditLogService(Path.Combine(_tempDir, "audit"), startFlushTimer: false);
            var journal = new DdlJournal(audit, ledger: null);
            var s = new CleanupServer("S1", "A");
            var scope = await Begin(s, ticked: true, CancellationToken.None, journal);
            scope.Active.Should().BeTrue();
            scope.Candidates.Should().BeEquivalentTo(new[] { "A", "B" }, "procedures only: never the function F or the table T");

            s.Create("B"); s.Create("F");   // the run
            await scope.DisposeAsync();

            s.Drops.Should().Equal("B");
            s.Exists("A").Should().BeTrue("A existed before the run: it survives");
            s.Exists("F").Should().BeTrue("a function is never dropped");
            s.Opens.Should().Be(2, "the drop runs on a SECOND, new connection");
            var drop = s.Commands.Single(c => c.Text == DiagnosticProcedureCleanup.DropStatement);
            drop.Parameters["@name"].Should().Be("B", "the name is bound, never spliced");
            drop.Text.Should().NotContain("B]").And.NotContain("'B'");
            audit.Flush();
            var lines = Directory.GetFiles(Path.Combine(_tempDir, "audit"), "audit-*.jsonl").SelectMany(File.ReadAllLines).ToList();
            lines.Count(l => l.Contains("ddl.diagnostic-cleanup") && l.Contains("\"EventType\":50")).Should().Be(1, "one journalled attempt");
            lines.Should().Contain(l => l.Contains("ddl.diagnostic-cleanup") && l.Contains("Succeeded"));
            scope.Warnings.Should().BeEmpty();
        }

        [Fact]
        public async Task Ticked_and_cancelled_mid_run_still_drops_under_its_own_token()
        {
            var s = new CleanupServer("S1", "A");
            using var caller = new CancellationTokenSource();
            var scope = await Begin(s, ticked: true, caller.Token);
            try
            {
                s.Create("B");
                caller.Cancel();
                throw new OperationCanceledException(caller.Token);
            }
            catch (OperationCanceledException) { }
            finally
            {
                await scope.DisposeAsync();
            }
            s.Drops.Should().Equal("B");
            s.ExecTokens.Last().IsCancellationRequested.Should().BeFalse("the drop never uses the run's cancelled token");
        }

        [Fact]
        public async Task Not_ticked_sends_nothing()
        {
            var s = new CleanupServer("S1", "A");
            var scope = await Begin(s, ticked: false, CancellationToken.None);
            s.Create("B");
            await scope.DisposeAsync();
            scope.Active.Should().BeFalse();
            s.Opens.Should().Be(0, "no snapshot query");
            s.Commands.Should().BeEmpty();
            s.Drops.Should().BeEmpty();
        }

        [Fact]
        public async Task A_snapshot_that_fails_turns_the_clean_up_off_and_says_so()
        {
            var s = new CleanupServer("S1") { FailSnapshot = true };
            var scope = await Begin(s, ticked: true, CancellationToken.None);
            s.FailSnapshot = false;
            s.Create("A"); s.Create("B");
            await scope.DisposeAsync();
            scope.Active.Should().BeFalse();
            s.Drops.Should().BeEmpty("it never drops without a snapshot");
            scope.Warnings.Should().Equal("Clean-up skipped on S1: SQLTriage could not list the procedures and result tables before the run.");
        }

        [Fact]
        public async Task A_failed_drop_does_not_stop_the_others_and_is_reported()
        {
            var s = new CleanupServer("S1") { FailDrop = "A" };
            var scope = await Begin(s, ticked: true, CancellationToken.None);
            s.Create("A"); s.Create("B");
            await scope.DisposeAsync();
            s.Drops.Should().Equal("B");
            scope.Warnings.Should().ContainSingle().Which.Should().StartWith("Clean-up on S1: could not remove dbo.A: ");
        }

        [Fact]
        public async Task The_snapshot_binds_the_names_as_a_json_array()
        {
            var s = new CleanupServer("S1");
            await Begin(s, ticked: true, CancellationToken.None);
            var snap = s.Commands.Single(c => c.Text == DiagnosticProcedureCleanup.SnapshotStatement);
            JsonSerializer.Deserialize<string[]>((string)snap.Parameters["@names"]!).Should().BeEquivalentTo("A", "B");
        }

        // ---- D3 (lane bundle-client-reported-sqltriage-bugs): result tables ---------------------------------------------

        private static IReadOnlyList<ScriptDisclosure> TableDisclosure() => new[]
        {
            RawDiagnosticsDisclosure.Analyse("t.sql", "CREATE PROCEDURE dbo.A AS SELECT 1;\nGO\nCREATE TABLE dbo.T (i INT);\nGO\nCREATE TABLE dbo.U (i INT);\n", null)
                with
                {
                    EditedSinceMeasured = false,
                    RuntimeObjectsMeasured = true,
                    RuntimeObjects = new[] { new DisclosedObject("dbo", "sqldba_sp_triage\u00AE_output", DisclosedKind.Table) },
                },
        };

        private const string BlitzOutput = "sqldba_sp_Blitz_output";

        /// <summary>GAP-4, from the real producer: ForSelected over a copy of sp_Blitz, either edited on this install or served as
        /// a signed script update. (This fixture used to hand-build an edited disclosure WITH RuntimeObjects, a shape ForSelected
        /// cannot send, which is why the comment claimed the table was removed while the code never removed it.)</summary>
        private IReadOnlyList<ScriptDisclosure> Changed(bool signedUpdate)
        {
            Directory.CreateDirectory(Path.Combine(_tempDir, "scripts"));
            var text = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "sp_Blitz.sql"));
            File.WriteAllText(Path.Combine(_tempDir, "scripts", "sp_Blitz.sql"), signedUpdate ? text : text + "\n-- one changed line\n");
            var config = new SQLTriage.Data.Models.ScriptConfiguration { Name = "sp_Blitz", ScriptPath = "sp_Blitz.sql", ExecutionParameters = "", Enabled = true };
            return RawDiagnosticsDisclosure.ForSelected(new[] { config }, _tempDir,
                (key, sha) => signedUpdate ? ScriptHashSource.SignedUpdate : ScriptHashSource.OperatorSupplied);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_changed_scripts_output_table_is_no_candidate_and_is_named_as_kept(bool signedUpdate)
        {
            var d = Changed(signedUpdate);
            d.Single().EditedSinceMeasured.Should().BeTrue();
            d.Single().RuntimeObjects.Should().BeEmpty();
            DiagnosticProcedureCleanup.TableCandidatesOf(d).Should().NotContain(BlitzOutput);
            DiagnosticProcedureCleanup.KeptOutputTablesOf(d).Select(o => o.Name).Should().Contain(BlitzOutput);
        }

        [Fact]
        public async Task Ticked_keeps_a_changed_scripts_output_table_and_names_it_in_the_result()
        {
            var s = new CleanupServer("S1");
            var scope = await Begin(s, ticked: true, CancellationToken.None, disclosure: Changed(signedUpdate: false));
            s.CreateTable(BlitzOutput);   // the run
            await scope.DisposeAsync();
            s.TableDrops.Should().NotContain(BlitzOutput);
            s.TableExists(BlitzOutput).Should().BeTrue();
            scope.KeptTables.Should().Contain(BlitzOutput);
            scope.Warnings.Should().Contain($"Clean-up on S1: kept the result table dbo.{BlitzOutput}, because its script changed after SQLTriage measured it, so SQLTriage cannot say this run created it.");
        }

        [Fact]
        public async Task A_changed_scripts_output_table_that_is_not_there_is_not_named()
        {
            var s = new CleanupServer("S1");
            var scope = await Begin(s, ticked: true, CancellationToken.None, disclosure: Changed(signedUpdate: false));
            await scope.DisposeAsync();
            scope.KeptTables.Should().NotContain(BlitzOutput);
            scope.Warnings.Should().NotContain(w => w.Contains(BlitzOutput));
        }

        [Fact]
        public async Task Ticked_drops_the_tables_this_run_created_and_keeps_and_names_one_that_was_there()
        {
            using var audit = new AuditLogService(Path.Combine(_tempDir, "audit-t"), startFlushTimer: false);
            var journal = new DdlJournal(audit, ledger: null);
            var s = new CleanupServer("S1");
            s.CreateTable("U");                                   // there before the run
            var scope = await Begin(s, ticked: true, CancellationToken.None, journal, TableDisclosure());
            scope.Active.Should().BeTrue();
            scope.TableCandidates.Should().BeEquivalentTo(new[] { "T", "U", "sqldba_sp_triage\u00AE_output" },
                "the static CREATE TABLEs and the footprint's runtime table");

            s.Create("A"); s.CreateTable("T"); s.CreateTable("sqldba_sp_triage\u00AE_output");   // the run
            await scope.DisposeAsync();

            s.Drops.Should().Equal("A");
            s.TableDrops.Should().BeEquivalentTo(new[] { "T", "sqldba_sp_triage\u00AE_output" });
            s.TableExists("U").Should().BeTrue("U existed before the run: it survives");
            scope.KeptTables.Should().Equal("U");
            scope.Warnings.Should().ContainSingle().Which.Should().Be(
                "Clean-up on S1: kept the result table dbo.U, because it was there before this run.");
            var drop = s.Commands.Single(c => c.Text == DiagnosticProcedureCleanup.TableDropStatement
                && (string)c.Parameters["@name"]! == "sqldba_sp_triage\u00AE_output");
            drop.Text.Should().NotContain("sqldba", "the name is bound, never spliced");
            DiagnosticProcedureCleanup.TableDropStatement.Should().Contain("QUOTENAME(@name)");
        }

        [Fact]
        public async Task Not_ticked_leaves_every_table()
        {
            var s = new CleanupServer("S1");
            var scope = await Begin(s, ticked: false, CancellationToken.None, disclosure: TableDisclosure());
            s.CreateTable("T");
            await scope.DisposeAsync();
            s.Commands.Should().BeEmpty();
            s.TableDrops.Should().BeEmpty();
            s.TableExists("T").Should().BeTrue("unticked, the result tables stay and serve as the 24 h cache");
        }

        /// <summary>B-12: two servers in parallel, each scope snapshots and drops on its OWN server.</summary>
        [Fact]
        public async Task Parallel_scopes_each_snapshot_and_drop_on_their_own_server()
        {
            var s1 = new CleanupServer("S1", "A");
            var s2 = new CleanupServer("S2", "B");
            async Task Run(CleanupServer s)
            {
                var scope = await Begin(s, ticked: true, CancellationToken.None);
                try { await Task.Yield(); s.Create("A"); s.Create("B"); }
                finally { await scope.DisposeAsync(); }
            }
            await Task.WhenAll(Run(s1), Run(s2));
            s1.Drops.Should().Equal("B");
            s2.Drops.Should().Equal("A");
        }

        /// <summary>A fake master: dbo procedures by name, the snapshot (OPENJSON @names) and the bound drop.</summary>
        internal sealed class CleanupServer
        {
            private readonly HashSet<string> _procs = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _tables = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> TableDrops = new();
            public readonly string Name;
            public readonly List<(string Text, Dictionary<string, object?> Parameters)> Commands = new();
            public readonly List<CancellationToken> ExecTokens = new();
            public readonly List<string> Drops = new();
            public int Opens;
            public bool FailSnapshot;
            public string? FailDrop;

            public CleanupServer(string name, params string[] existing)
            {
                Name = name;
                foreach (var e in existing) _procs.Add(e);
            }

            public void Create(string proc) { lock (_procs) _procs.Add(proc); }
            public bool Exists(string proc) { lock (_procs) return _procs.Contains(proc); }
            public void CreateTable(string table) { lock (_tables) _tables.Add(table); }
            public bool TableExists(string table) { lock (_tables) return _tables.Contains(table); }

            public Task<DbConnection> Open(CancellationToken ct)
            {
                Interlocked.Increment(ref Opens);
                return Task.FromResult<DbConnection>(new Conn(this));
            }

            /// <summary>A procedure's stored text, for DiagnosticProcedureInstallCheck.DefinitionStatement; null = there, unreadable.</summary>
            public readonly Dictionary<string, string?> Definitions = new(StringComparer.OrdinalIgnoreCase);
            public bool FailDefinitionRead;
            public void Install(string proc, string? definition) { lock (_procs) { _procs.Add(proc); Definitions[proc] = definition; } }

            internal List<object?[]> Execute(string text, Dictionary<string, object?> p, CancellationToken ct)
            {
                if (text.StartsWith(SqlSessionSafety.DefaultPrefix, StringComparison.Ordinal))
                    text = text[SqlSessionSafety.DefaultPrefix.Length..];   // the check's commands carry the session preamble
                lock (Commands) { Commands.Add((text, p)); ExecTokens.Add(ct); }
                if (text == DiagnosticProcedureInstallCheck.DefinitionStatement)
                {
                    if (FailDefinitionRead) throw RawDiagnosticsTestSql.Error("A transport-level error occurred.");
                    var name = (string)p["@name"]!;
                    lock (_procs)
                        return _procs.Contains(name)
                            ? new List<object?[]> { new object?[] { Definitions.GetValueOrDefault(name) } }
                            : new List<object?[]>();
                }
                if (text == DiagnosticProcedureCleanup.SnapshotStatement)
                {
                    if (FailSnapshot) throw RawDiagnosticsTestSql.Error("Invalid object name 'OPENJSON'.");
                    var names = JsonSerializer.Deserialize<string[]>((string)p["@names"]!)!;
                    lock (_procs) return names.Where(_procs.Contains).Select(n => new object?[] { n }).ToList();
                }
                if (text == DiagnosticProcedureCleanup.TableSnapshotStatement)
                {
                    var names = JsonSerializer.Deserialize<string[]>((string)p["@names"]!)!;
                    lock (_tables) return names.Where(_tables.Contains).Select(n => new object?[] { n }).ToList();
                }
                if (text == DiagnosticProcedureCleanup.TableDropStatement)
                {
                    var n = (string)p["@name"]!;
                    lock (_tables) _tables.Remove(n);
                    lock (TableDrops) TableDrops.Add(n);
                    return new List<object?[]>();
                }
                if (text == DiagnosticProcedureCleanup.DropStatement)
                {
                    var n = (string)p["@name"]!;
                    if (string.Equals(n, FailDrop, StringComparison.OrdinalIgnoreCase))
                        throw RawDiagnosticsTestSql.Error("Cannot drop the procedure because it is in use.");
                    lock (_procs) _procs.Remove(n);
                    lock (Drops) Drops.Add(n);
                    return new List<object?[]>();
                }
                if (text.StartsWith("SET ", StringComparison.OrdinalIgnoreCase)) return new List<object?[]>();
                throw new InvalidOperationException("unexpected command: " + text);
            }

            private sealed class Conn : DbConnection
            {
                private readonly CleanupServer _s;
                public Conn(CleanupServer s) => _s = s;
                public override string ConnectionString { get; set; } = "Server=fake";
                public override string Database => "master";
                public override string DataSource => _s.Name;
                public override string ServerVersion => "16.0.0";
                public override ConnectionState State => ConnectionState.Open;
                public override void ChangeDatabase(string databaseName) { }
                public override void Close() { }
                public override void Open() { }
                protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
                protected override DbCommand CreateDbCommand() => new Cmd(_s) { Connection = this };
            }

            private sealed class Cmd : DbCommand
            {
                private readonly CleanupServer _s;
                private readonly Params _p = new();
                public Cmd(CleanupServer s) => _s = s;
                public override string CommandText { get; set; } = "";
                public override int CommandTimeout { get; set; }
                public override CommandType CommandType { get; set; }
                public override bool DesignTimeVisible { get; set; }
                public override UpdateRowSource UpdatedRowSource { get; set; }
                protected override DbConnection? DbConnection { get; set; }
                protected override DbParameterCollection DbParameterCollection => _p;
                protected override DbTransaction? DbTransaction { get; set; }
                public override void Cancel() { }
                public override void Prepare() { }
                protected override DbParameter CreateDbParameter() => new Param();
                private Dictionary<string, object?> Bound() => _p.Items.ToDictionary(x => x.ParameterName, x => (object?)x.Value);
                public override int ExecuteNonQuery() => throw new NotSupportedException("async only");
                public override object? ExecuteScalar() => throw new NotSupportedException("async only");
                protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException("async only");
                public override Task<int> ExecuteNonQueryAsync(CancellationToken ct) { _s.Execute(CommandText, Bound(), ct); return Task.FromResult(0); }
                public override Task<object?> ExecuteScalarAsync(CancellationToken ct) => Task.FromResult<object?>(null);
                protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct) =>
                    Task.FromResult<DbDataReader>(new FakeReader(_s.Execute(CommandText, Bound(), ct)));
            }

            private sealed class Param : DbParameter
            {
                public override DbType DbType { get; set; }
                public override ParameterDirection Direction { get; set; }
                public override bool IsNullable { get; set; }
                public override string ParameterName { get; set; } = "";
                public override string SourceColumn { get; set; } = "";
                public override object? Value { get; set; }
                public override bool SourceColumnNullMapping { get; set; }
                public override int Size { get; set; }
                public override void ResetDbType() { }
            }

            private sealed class Params : DbParameterCollection
            {
                public readonly List<DbParameter> Items = new();
                public override int Count => Items.Count;
                public override object SyncRoot => Items;
                public override int Add(object value) { Items.Add((DbParameter)value); return Items.Count - 1; }
                public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
                public override void Clear() => Items.Clear();
                public override bool Contains(object value) => Items.Contains((DbParameter)value);
                public override bool Contains(string value) => Items.Any(i => i.ParameterName == value);
                public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);
                public override IEnumerator GetEnumerator() => Items.GetEnumerator();
                public override int IndexOf(object value) => Items.IndexOf((DbParameter)value);
                public override int IndexOf(string parameterName) => Items.FindIndex(i => i.ParameterName == parameterName);
                public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);
                public override void Remove(object value) => Items.Remove((DbParameter)value);
                public override void RemoveAt(int index) => Items.RemoveAt(index);
                public override void RemoveAt(string parameterName) => Items.RemoveAt(IndexOf(parameterName));
                protected override DbParameter GetParameter(int index) => Items[index];
                protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];
                protected override void SetParameter(int index, DbParameter value) => Items[index] = value;
                protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = value;
            }
        }
    }
}
