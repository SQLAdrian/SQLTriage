/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Tests.Editions;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8n (lane service-first-u8-stage2, ruling R4, critic B-04): the restore PLAN and the guarded option set.
    /// </summary>
    public class RawDiagnosticsSettingGuardTests
    {
        private const string Sao = RawDiagnosticsSettingGuard.ShowAdvancedOptions;
        private const string Xp = "xp_cmdshell";
        private const string Ole = "Ole Automation Procedures";

        private readonly ITestOutputHelper _out;
        public RawDiagnosticsSettingGuardTests(ITestOutputHelper output) => _out = output;

        internal static Dictionary<string, (int Value, int InUse)> S(int xp, int ole, int sao) =>
            new(StringComparer.OrdinalIgnoreCase) { [Xp] = (xp, xp), [Ole] = (ole, ole), [Sao] = (sao, sao) };

        [Fact]
        public void Options_are_the_three_in_restore_order()
        {
            RawDiagnosticsSettingGuard.Options.Should().Equal(Xp, Ole, Sao);
        }

        /// <summary>B-04 row: show advanced options 1 before, 0 after (stpChecklist resets it to 0 unconditionally).</summary>
        [Fact]
        public void restores_a_lowered_option()
        {
            var plan = RawDiagnosticsSettingGuard.Plan(S(0, 0, 1), S(0, 0, 0));
            plan.Should().Equal(new RawDiagnosticsSettingGuard.PlannedSet(Sao, 1));
        }

        [Fact]
        public void restores_raised_options_dependents_first()
        {
            var plan = RawDiagnosticsSettingGuard.Plan(S(0, 0, 0), S(1, 1, 1));
            plan.Should().Equal(
                new RawDiagnosticsSettingGuard.PlannedSet(Xp, 0),
                new RawDiagnosticsSettingGuard.PlannedSet(Ole, 0),
                new RawDiagnosticsSettingGuard.PlannedSet(Sao, 0));
        }

        [Fact]
        public void raises_show_advanced_options_first_when_a_dependent_must_change_while_it_is_0()
        {
            // Ole 1 with show advanced options 0 before; the script set both to 0.
            var plan = RawDiagnosticsSettingGuard.Plan(S(0, 1, 0), S(0, 0, 0));
            plan.Should().Equal(
                new RawDiagnosticsSettingGuard.PlannedSet(Sao, 1),
                new RawDiagnosticsSettingGuard.PlannedSet(Ole, 1),
                new RawDiagnosticsSettingGuard.PlannedSet(Sao, 0));
        }

        [Fact]
        public void An_unchanged_server_gets_no_statement()
        {
            RawDiagnosticsSettingGuard.Plan(S(1, 0, 1), S(1, 0, 1)).Should().BeEmpty();
        }

        /// <summary>
        /// STRUCTURE (ScriptDom): every option named by a string literal as the first argument of an sp_configure
        /// ExecuteStatement (matched on the LAST identifier, so sys.sp_configure and master.dbo.sp_configure count; A-12),
        /// in every script ENABLED in Config/script-configurations.json, is in <see cref="RawDiagnosticsSettingGuard.Options"/>.
        /// Named exclusion (ruling R4c): Check_BP_Servers.sql, "disabled; swept by queue item
        /// stpchecklist-ole-automation-egress". If it is ever enabled this test fails and the exclusion must be re-ruled.
        /// </summary>
        [Fact]
        public void Every_shipped_sp_configure_option_is_guarded()
        {
            var excluded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Check_BP_Servers.sql"] = "disabled; swept by queue item stpchecklist-ole-automation-egress",
            };
            var root = RawPassedScan.RepoRoot().FullName;
            var entries = ShippedScripts.Entries(root);
            entries.Should().NotBeEmpty();
            foreach (var x in excluded)
                entries.Should().Contain(e => string.Equals(e.ScriptPath, x.Key, StringComparison.OrdinalIgnoreCase) && !e.Enabled,
                    $"the named exclusion {x.Key} holds only while it is shipped DISABLED ({x.Value})");

            var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries.Where(e => e.Enabled && !excluded.ContainsKey(e.ScriptPath)))
            {
                var text = File.ReadAllText(Path.Combine(root, "scripts", e.ScriptPath));
                foreach (var o in ShippedScripts.SpConfigureOptions(text))
                {
                    _out.WriteLine($"{e.ScriptPath}: sp_configure '{o}'");
                    seen.Add(o);
                }
            }
            seen.Should().Contain(new[] { Xp, Sao }, "liveness: sp_triage names these two (stpChecklist_Seguranca named Ole "
                + "Automation Procedures until its check 606 was removed on 2026-10-10; the guard keeps it, defence in depth)");
            seen.Where(o => !RawDiagnosticsSettingGuard.Options.Contains(o, StringComparer.OrdinalIgnoreCase)).Should().BeEmpty(
                "every option an enabled shipped script changes must be put back by the guard (INV-8n)");
        }
    }

    /// <summary>Shared readers over the shipped script set (Config/script-configurations.json + scripts/).</summary>
    internal static class ShippedScripts
    {
        internal sealed record Entry(string Name, string ScriptPath, bool Enabled, string ExecutionParameters);

        internal static IReadOnlyList<Entry> Entries(string repoRoot)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "Config", "script-configurations.json")));
            return doc.RootElement.EnumerateArray().Select(e => new Entry(
                e.GetProperty("Name").GetString() ?? "",
                e.GetProperty("ScriptPath").GetString() ?? "",
                e.GetProperty("Enabled").GetBoolean(),
                e.TryGetProperty("ExecutionParameters", out var p) ? p.GetString() ?? "" : "")).ToList();
        }

        internal static IEnumerable<string> SpConfigureOptions(string scriptText)
        {
            foreach (var b in SqlGoBatchSplitter.Split(scriptText).Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var tree = new TSql160Parser(true).Parse(new StringReader(b), out _);
                var v = new SpConfigureVisitor();
                tree?.Accept(v);
                foreach (var o in v.Options) yield return o;
            }
        }

        private sealed class SpConfigureVisitor : TSqlFragmentVisitor
        {
            public readonly List<string> Options = new();
            public override void ExplicitVisit(ExecuteStatement node)
            {
                if (node.ExecuteSpecification?.ExecutableEntity is ExecutableProcedureReference r
                    && string.Equals(r.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value, "sp_configure", StringComparison.OrdinalIgnoreCase)
                    && r.Parameters.Count > 0 && r.Parameters[0].ParameterValue is StringLiteral s)
                    Options.Add(s.Value);
                base.ExplicitVisit(node);
            }
        }
    }

    /// <summary>
    /// INV-8n's restore, driven the way DiagnosticScriptRunner.ExecuteScriptAsync drives it (critic B-13 (2)): read
    /// before, a body that changes the settings, the caller CANCELS its token and the body then throws a SqlException
    /// (A-09: a cancelled SqlClient command surfaces as SqlException number 0, never an OperationCanceledException),
    /// and the restore runs in the finally. "A SECOND connection" = a second OpenNew call. The runner's own wiring is
    /// DiagnosticScriptRunnerGuardWiringTests (IL); the live proof is FullDiagnosticsLiveTests (gate, AG2).
    /// </summary>
    public class RawDiagnosticsRestoreOnCancelTests : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "rawdiag-restore-" + Guid.NewGuid().ToString("N"));
        public RawDiagnosticsRestoreOnCancelTests() => Directory.CreateDirectory(_tempDir);
        public void Dispose() { try { Directory.Delete(_tempDir, true); } catch { } }

        private static SqlException Severe() =>
            SqlExceptionTestFactory.Create(0, 11, 0, 0, "fake", "A severe error occurred on the current command.  The results, if any, should be discarded.");

        private static (RawDiagnosticsSettingGuard Guard, FakeServer Server) NewGuard(Dictionary<string, (int, int)> state)
        {
            var server = new FakeServer(state);
            var guard = new RawDiagnosticsSettingGuard("Server=fake;Database=master", "FAKE01", NullLogger.Instance)
            {
                DeniedWait = TimeSpan.FromMilliseconds(10),
                PollInterval = TimeSpan.FromMilliseconds(5),
            };
            guard.OpenNew = server.Open;
            return (guard, server);
        }

        private static async Task RunLikeTheRunner(RawDiagnosticsSettingGuard guard, FakeServer server, CancellationTokenSource caller,
            Action<FakeServer> scriptChanges, List<RawDiagnosticsSettingGuard.RestoreReport> reports, DdlJournal? journal = null)
        {
            var before = await guard.ReadAsync(caller.Token);
            try
            {
                scriptChanges(server);
                caller.Cancel();
                throw Severe();
            }
            finally
            {
                reports.Add(await guard.RestoreAsync(before, "stpChecklist_Seguranca", runSessionId: 55, journal));
            }
        }

        [Fact]
        public async Task Ole_Automation_switched_on_during_a_cancel_is_restored_to_0()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();

            var act = () => RunLikeTheRunner(guard, server, caller, s => { s.Set("show advanced options", 1); s.Set("Ole Automation Procedures", 1); }, reports);

            (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(0, "the restore never replaces the propagating exception");
            server.State["Ole Automation Procedures"].Should().Be((0, 0));
            server.State["show advanced options"].Should().Be((0, 0));
            server.Opens.Should().Be(2, "the restore runs on a SECOND, new connection");
            server.OpenTokens.Last().IsCancellationRequested.Should().BeFalse("the restore never uses the caller's cancelled token");
            server.ExecTokens.Last().IsCancellationRequested.Should().BeFalse();
            reports.Single().Failures.Should().BeEmpty();
            server.Sets.Should().Equal(("Ole Automation Procedures", 0), ("show advanced options", 0));
        }

        /// <summary>A-03 row: show advanced options 1 before, 0 after a cancel -> restored to 1.</summary>
        [Fact]
        public async Task show_advanced_options_lowered_during_a_cancel_is_restored_to_1()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 1));
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();

            var act = () => RunLikeTheRunner(guard, server, caller, s => s.Set("show advanced options", 0), reports);

            await act.Should().ThrowAsync<SqlException>();
            server.State["show advanced options"].Should().Be((1, 1));
            server.Sets.Should().Equal(("show advanced options", 1));
        }

        [Fact]
        public async Task Every_restore_statement_binds_the_name_and_the_value()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();
            var act = () => RunLikeTheRunner(guard, server, caller, s => { s.Set("show advanced options", 1); s.Set("xp_cmdshell", 1); }, reports);
            await act.Should().ThrowAsync<SqlException>();

            var restores = server.Commands.Where(c => c.Text.Contains("sp_configure", StringComparison.OrdinalIgnoreCase)).ToList();
            restores.Should().HaveCount(2);
            restores.Should().OnlyContain(c => c.Text == RawDiagnosticsSettingGuard.RestoreStatement,
                "the option name and value are never spliced into the text");
            restores.Should().OnlyContain(c => c.Parameters.ContainsKey("@n") && c.Parameters.ContainsKey("@v"));
        }

        [Fact]
        public async Task A_restore_that_cannot_connect_never_replaces_the_propagating_exception()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            server.FailOpenNumber = 2;
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();

            var act = () => RunLikeTheRunner(guard, server, caller, s => s.Set("xp_cmdshell", 1), reports);

            (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(0);
            reports.Single().Failures.Should().ContainSingle().Which.Should().Contain("sys.configurations",
                "the operator is told what to check by hand");
        }

        [Fact]
        public async Task A_failed_restore_statement_is_journalled_Failed_and_reported_with_the_statement()
        {
            using var audit = new AuditLogService(Path.Combine(_tempDir, "audit"), startFlushTimer: false);
            var journal = new DdlJournal(audit, ledger: null);
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            server.FailSetOption = "xp_cmdshell";
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();

            var act = () => RunLikeTheRunner(guard, server, caller, s => { s.Set("show advanced options", 1); s.Set("xp_cmdshell", 1); }, reports, journal);
            await act.Should().ThrowAsync<SqlException>();

            reports.Single().Failures.Should().ContainSingle().Which.Should().Contain("EXEC sys.sp_configure N'xp_cmdshell', 0; RECONFIGURE;");
            server.State["show advanced options"].Should().Be((0, 0), "the other option is still put back");
            audit.Flush();
            var lines = Directory.GetFiles(Path.Combine(_tempDir, "audit"), "audit-*.jsonl").SelectMany(File.ReadAllLines).ToList();
            lines.Count(l => l.Contains("ddl.diagnostic-restore")).Should().BeGreaterThanOrEqualTo(4, "attempt + outcome for each of the two statements");
            lines.Should().Contain(l => l.Contains("ddl.diagnostic-restore") && l.Contains("Failed"));
            lines.Should().Contain(l => l.Contains("ddl.diagnostic-restore") && l.Contains("Succeeded"));
        }

        [Fact]
        public async Task The_restore_waits_for_the_run_session_request_to_end()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            server.WaitAnswers.Enqueue(1);
            server.WaitAnswers.Enqueue(1);
            server.WaitAnswers.Enqueue(0);
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();
            var act = () => RunLikeTheRunner(guard, server, caller, s => s.Set("xp_cmdshell", 1), reports);
            await act.Should().ThrowAsync<SqlException>();

            var texts = server.Commands.Select(c => c.Text).ToList();
            texts.Count(t => t == RawDiagnosticsSettingGuard.WaitStatement).Should().Be(3);
            texts.FindLastIndex(t => t == RawDiagnosticsSettingGuard.WaitStatement)
                .Should().BeLessThan(texts.FindLastIndex(t => t == RawDiagnosticsSettingGuard.ReadStatement), "the settings are read after the wait");
            server.Commands.First(c => c.Text == RawDiagnosticsSettingGuard.WaitStatement).Parameters["@spid"].Should().Be(55);
            server.State["xp_cmdshell"].Should().Be((0, 0));
        }

        [Fact]
        public async Task Without_VIEW_SERVER_STATE_the_restore_waits_a_fixed_time_once()
        {
            var (guard, server) = NewGuard(RawDiagnosticsSettingGuardTests.S(0, 0, 0));
            server.WaitAnswers.Enqueue(-1);
            using var caller = new CancellationTokenSource();
            var reports = new List<RawDiagnosticsSettingGuard.RestoreReport>();
            var act = () => RunLikeTheRunner(guard, server, caller, s => s.Set("xp_cmdshell", 1), reports);
            await act.Should().ThrowAsync<SqlException>();
            server.Commands.Count(c => c.Text == RawDiagnosticsSettingGuard.WaitStatement).Should().Be(1);
            server.State["xp_cmdshell"].Should().Be((0, 0));
        }
    }

    /// <summary>
    /// A fake server for the guard: sys.configurations for the three options, the wait query and sp_configure, with
    /// bound parameters. Every command, its parameters and its token are recorded.
    /// </summary>
    internal sealed class FakeServer
    {
        public readonly Dictionary<string, (int Value, int InUse)> State;
        public readonly List<(string Text, Dictionary<string, object?> Parameters)> Commands = new();
        public readonly List<(string, int)> Sets = new();
        public readonly List<CancellationToken> OpenTokens = new();
        public readonly List<CancellationToken> ExecTokens = new();
        public readonly Queue<int> WaitAnswers = new();
        public int Opens;
        public int FailOpenNumber;
        public string? FailSetOption;

        public FakeServer(Dictionary<string, (int, int)> state) =>
            State = new Dictionary<string, (int Value, int InUse)>(state, StringComparer.OrdinalIgnoreCase);

        public void Set(string option, int v) => State[option] = (v, v);

        public Task<DbConnection> Open(CancellationToken ct)
        {
            Opens++;
            OpenTokens.Add(ct);
            if (Opens == FailOpenNumber)
                throw RawDiagnosticsTestSql.Error("A network-related or instance-specific error occurred while establishing a connection to SQL Server.");
            return Task.FromResult<DbConnection>(new Conn(this));
        }

        internal object? Execute(string text, Dictionary<string, object?> p, CancellationToken ct, out FakeReader? reader)
        {
            ExecTokens.Add(ct);
            Commands.Add((text, p));
            reader = null;
            if (text == RawDiagnosticsSettingGuard.ReadStatement)
            {
                reader = new FakeReader(State.Select(kv => new object?[] { kv.Key, kv.Value.Value, kv.Value.InUse }).ToList());
                return null;
            }
            if (text == RawDiagnosticsSettingGuard.WaitStatement)
                return WaitAnswers.Count > 0 ? WaitAnswers.Dequeue() : 0;
            if (text == RawDiagnosticsSettingGuard.RestoreStatement)
            {
                var n = (string)p["@n"]!;
                var v = Convert.ToInt32(p["@v"]);
                if (string.Equals(n, FailSetOption, StringComparison.OrdinalIgnoreCase))
                    throw RawDiagnosticsTestSql.Error("User does not have permission to perform this action.");
                Sets.Add((n, v));
                Set(n, v);
                return 0;
            }
            throw new InvalidOperationException("unexpected command: " + text);
        }

        private sealed class Conn : DbConnection
        {
            private readonly FakeServer _s;
            private ConnectionState _state = ConnectionState.Open;
            public Conn(FakeServer s) => _s = s;
            public override string ConnectionString { get; set; } = "Server=fake";
            public override string Database => "master";
            public override string DataSource => "FAKE01";
            public override string ServerVersion => "16.0.0";
            public override ConnectionState State => _state;
            public override void ChangeDatabase(string databaseName) { }
            public override void Close() => _state = ConnectionState.Closed;
            public override void Open() => _state = ConnectionState.Open;
            protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => throw new NotSupportedException();
            protected override DbCommand CreateDbCommand() => new Cmd(_s) { Connection = this };
        }

        private sealed class Cmd : DbCommand
        {
            private readonly FakeServer _s;
            private readonly Params _p = new();
            public Cmd(FakeServer s) => _s = s;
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
            public override Task<int> ExecuteNonQueryAsync(CancellationToken ct) { _s.Execute(CommandText, Bound(), ct, out _); return Task.FromResult(0); }
            public override Task<object?> ExecuteScalarAsync(CancellationToken ct) => Task.FromResult(_s.Execute(CommandText, Bound(), ct, out _));
            protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct)
            {
                _s.Execute(CommandText, Bound(), ct, out var r);
                return Task.FromResult<DbDataReader>(r ?? new FakeReader(new List<object?[]>()));
            }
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

    internal sealed class FakeReader : DbDataReader
    {
        private readonly List<object?[]> _rows;
        private int _i = -1;
        public FakeReader(List<object?[]> rows) => _rows = rows;
        public override int FieldCount => _rows.FirstOrDefault()?.Length ?? 0;
        public override bool HasRows => _rows.Count > 0;
        public override bool IsClosed => false;
        public override int Depth => 0;
        public override int RecordsAffected => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => throw new NotSupportedException();
        public override bool Read() => ++_i < _rows.Count;
        public override Task<bool> ReadAsync(CancellationToken ct) => Task.FromResult(Read());
        public override bool NextResult() => false;
        public override object GetValue(int ordinal) => _rows[_i][ordinal] ?? DBNull.Value;
        public override string GetString(int ordinal) => (string)_rows[_i][ordinal]!;
        public override int GetInt32(int ordinal) => Convert.ToInt32(_rows[_i][ordinal]);
        public override bool IsDBNull(int ordinal) => _rows[_i][ordinal] is null;
        public override int GetOrdinal(string name) => throw new NotSupportedException();
        public override string GetName(int ordinal) => "c" + ordinal;
        public override string GetDataTypeName(int ordinal) => "sql_variant";
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override int GetValues(object[] values) => 0;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int o, long fo, byte[]? b, int bo, int len) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int o, long fo, char[]? b, int bo, int len) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override IEnumerator GetEnumerator() => throw new NotSupportedException();
    }

    internal static class RawDiagnosticsTestSql
    {
        internal static SqlException Error(string message) => SqlExceptionTestFactory.Create(50000, 16, 1, 0, "fake", message);
    }

    /// <summary>
    /// INV-8n wiring, STRUCTURE (IL, critic B-13 (3)): DiagnosticScriptRunner.ExecuteScriptAsync's state machine calls
    /// RawDiagnosticsSettingGuard.ReadAsync and RestoreAsync. Pins presence only.
    /// </summary>
    public class DiagnosticScriptRunnerGuardWiringTests
    {
        private readonly ITestOutputHelper _out;
        public DiagnosticScriptRunnerGuardWiringTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void ExecuteScriptAsync_reads_before_and_restores_after_every_script()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "none: pins two call PRESENCES in ExecuteScriptAsync's state machine");
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var callees = ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).ToList();
            _out.WriteLine($"ExecuteScriptAsync (+ state machine) callees: {callees.Count}");
            callees.Should().NotBeEmpty("liveness: the IL reader must see the method's calls");
            callees.Should().Contain(c => ProductIl.Is(c, typeof(RawDiagnosticsSettingGuard), nameof(RawDiagnosticsSettingGuard.ReadAsync)),
                "the runner reads the guarded settings before every script (INV-8n, R4a)");
            callees.Should().Contain(c => ProductIl.Is(c, typeof(RawDiagnosticsSettingGuard), nameof(RawDiagnosticsSettingGuard.RestoreAsync)),
                "the runner puts the guarded settings back after every script (INV-8n)");
        }

        // ---- lane service-first-u8-stage2b: G-02 (critic C-01) and INV-8r (critic C-02), STRUCTURE over IL ----

        private static MethodInfo MoveNext()
        {
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var sm = m.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
            return sm.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        }

        private sealed record Ins(int Offset, OpCode Op, MethodBase? Callee, FieldInfo? Field, int? Target, int Next);

        /// <summary>Decodes a body with SessionSafetyAnalyzer.Decode and resolves call targets, fields and branch targets.</summary>
        private static List<Ins> Decode(MethodBase m)
        {
            var il = m.GetMethodBody()!.GetILAsByteArray()!;
            var list = new List<Ins>();
            foreach (var x in SessionSafetyAnalyzer.Decode(il))
            {
                MethodBase? callee = x.Op.OperandType == OperandType.InlineMethod ? SessionSafetyAnalyzer.Resolve(m.Module, x.Token, m) : null;
                FieldInfo? field = null;
                if (x.Op.OperandType == OperandType.InlineField)
                    try { field = m.Module.ResolveField(x.Token, m.DeclaringType!.IsGenericType ? m.DeclaringType.GetGenericArguments() : null, null); } catch { }
                int? target = x.Op.OperandType switch
                {
                    OperandType.ShortInlineBrTarget => x.Next + unchecked((sbyte)il[x.Next - 1]),
                    OperandType.InlineBrTarget => x.Next + BitConverter.ToInt32(il, x.Next - 4),
                    _ => null,
                };
                list.Add(new Ins(x.Offset, x.Op, callee, field, target, x.Next));
            }
            return list;
        }

        private static bool IsCall(Ins i, Type declaring, string name) =>
            i.Callee is { } c && c.DeclaringType == declaring && c.Name == name;

        /// <summary>
        /// INV-8n wired (G-02, critic C-01). In ExecuteScriptAsync's state machine MoveNext: (1) a catch region whose catch
        /// type is System.Object (the compiler's await-in-finally capture) has a TRY range holding every RunCommandAsync
        /// call (the install, ExecutionTest, EXEC and output steps); (2) the RawDiagnosticsSettingGuard.RestoreAsync call
        /// lies after that region's handler and before the next ExceptionDispatchInfo.Capture (the rethrow); (3) between
        /// the region's end and the call, ldfld &lt;settingsBefore&gt; is followed by brfalse whose target is AFTER the
        /// call (mutation GM1 "if (settingsBefore is null)" compiles to brtrue: red); (4) the argument sequence of the
        /// call loads the hoisted &lt;runSessionId&gt; field (mutation GM7 passes null: initobj, red). Release-frozen.
        /// </summary>
        [Fact]
        public void Restore_runs_on_every_exit_and_gets_the_spid()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the await-in-finally IL shape of ExecuteScriptAsync (catch object region, RestoreAsync after it), 2026-10-12, Release");
            var mn = MoveNext();
            var ins = Decode(mn);
            ins.Should().NotBeEmpty("liveness: the IL reader must see the state machine's body");

            var runs = ins.Where(i => IsCall(i, typeof(DiagnosticScriptRunner), "RunCommandAsync")).Select(i => i.Offset).ToList();
            runs.Count.Should().BeGreaterThanOrEqualTo(4, "the install, ExecutionTest, EXEC and output steps each call RunCommandAsync");

            var region = mn.GetMethodBody()!.ExceptionHandlingClauses
                .Where(c => c.Flags == ExceptionHandlingClauseOptions.Clause && c.CatchType == typeof(object))
                .Where(c => runs.All(o => o >= c.TryOffset && o < c.TryOffset + c.TryLength))
                .OrderBy(c => c.TryLength)
                .FirstOrDefault();
            region.Should().NotBeNull("(1) every runner command sits inside the try of the await-in-finally capture region");
            var regionEnd = region!.HandlerOffset + region.HandlerLength;
            _out.WriteLine($"catch(object) try {region.TryOffset}-{region.TryOffset + region.TryLength} handler {region.HandlerOffset}-{regionEnd}");

            var restore = ins.Where(i => IsCall(i, typeof(RawDiagnosticsSettingGuard), nameof(RawDiagnosticsSettingGuard.RestoreAsync))).ToList();
            restore.Should().ContainSingle("one restore call in the finally");
            var call = restore[0].Offset;
            _out.WriteLine($"RestoreAsync at IL {call}");
            call.Should().BeGreaterThan(regionEnd, "(2) the restore runs after the capture region, i.e. in the finally body");
            var capture = ins.Where(i => i.Offset > regionEnd && IsCall(i, typeof(System.Runtime.ExceptionServices.ExceptionDispatchInfo), "Capture"))
                .Select(i => i.Offset).DefaultIfEmpty(int.MaxValue).Min();
            call.Should().BeLessThan(capture, "(2) the restore runs before the captured exception is rethrown");

            var window = ins.Where(i => i.Offset > regionEnd && i.Offset < call).ToList();
            var guardIdx = window.FindIndex(i => i.Op == OpCodes.Ldfld && i.Field?.Name.StartsWith("<settingsBefore>", StringComparison.Ordinal) == true
                && window.IndexOf(i) + 1 < window.Count
                && (window[window.IndexOf(i) + 1].Op == OpCodes.Brfalse || window[window.IndexOf(i) + 1].Op == OpCodes.Brfalse_S)
                && window[window.IndexOf(i) + 1].Target > call);
            guardIdx.Should().BeGreaterThanOrEqualTo(0,
                "(3) the restore is skipped ONLY when settingsBefore is null (ldfld <settingsBefore> then brfalse past the call)");

            window.Skip(guardIdx).Should().Contain(i => i.Op == OpCodes.Ldfld && i.Field != null
                    && i.Field.Name.StartsWith("<runSessionId>", StringComparison.Ordinal),
                "(4) the restore is passed the run session's captured @@SPID");
        }

        /// <summary>
        /// INV-8r (critic C-02 row b): ExecuteScriptAsync's state machine makes ZERO direct calls to
        /// DbCommand/SqlCommand ExecuteReaderAsync or ExecuteNonQueryAsync and at least four calls to RunCommandAsync,
        /// the ONE member that registers the token to Cancel and drains every set under it. Liveness: callees non-empty.
        /// The @@SPID ExecuteScalarAsync and ProcedureExistsAsync stay outside by ruling (C-02). Release-frozen.
        /// </summary>
        [Fact]
        public void Every_runner_command_is_cancellable()
        {
            ProductAssemblyBuildConfiguration.RequireTheBuildConfigurationTheseNumbersWereFrozenIn(ProductIl.Product, _out,
                "the floor of 4 RunCommandAsync calls in ExecuteScriptAsync's state machine (2026-10-12, Release)");
            var m = typeof(DiagnosticScriptRunner).GetMethod(nameof(DiagnosticScriptRunner.ExecuteScriptAsync))!;
            var callees = ProductIl.WithStateMachine(m).SelectMany(ProductIl.Callees).ToList();
            callees.Should().NotBeEmpty("liveness");
            var direct = callees.Where(c => (c.Name == "ExecuteReaderAsync" || c.Name == "ExecuteNonQueryAsync")
                && c.DeclaringType != null && typeof(DbCommand).IsAssignableFrom(c.DeclaringType)).ToList();
            direct.Should().BeEmpty("every command runs through RunCommandAsync, so the token cancels it");
            callees.Count(c => c.DeclaringType == typeof(DiagnosticScriptRunner) && c.Name == "RunCommandAsync")
                .Should().BeGreaterThanOrEqualTo(4, "the install, ExecutionTest, EXEC and output steps");
        }
    }
}
