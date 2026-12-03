/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INV-8r (lane service-first-u8-stage2b, ruling R1, critic C-02 row a): DiagnosticScriptRunner.RunCommandAsync, the
    /// ONE member every Full Diagnostics command runs through. The fake reader behaves like SqlClient after the first
    /// result set: it IGNORES the token and blocks until the command itself is cancelled (an attention), so only the
    /// token registration to DbCommand.Cancel can stop it. Delete the registration and the first row hangs: red.
    /// The structure row is DiagnosticScriptRunnerGuardWiringTests.Every_runner_command_is_cancellable; the live leg is
    /// FullDiagnosticsLiveTests.Cancel_stops_sp_Blitz_mid_run (gate, AG2).
    /// </summary>
    public class DiagnosticScriptRunnerCancelTests
    {
        [Fact]
        public async Task A_cancel_after_the_first_set_cancels_the_command_and_surfaces_as_cancelled()
        {
            var cmd = new BlockingCommand();
            using var cts = new CancellationTokenSource();
            var firstSetRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = DiagnosticScriptRunner.RunCommandAsync(cmd, cts.Token, async (rd, t) =>
            {
                while (await rd.ReadAsync(t)) { }
                firstSetRead.SetResult();
                return 0;
            });
            await firstSetRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            run.IsCompleted.Should().BeFalse("the reader blocks in the second set until the command is cancelled");

            cts.Cancel();
            var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));
            done.Should().BeSameAs(run, "the token must cancel the command; a run that ignores Cancel is the G-04 defect");
            cmd.Cancelled.Should().BeTrue("DbCommand.Cancel was called by the token registration");
            await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>(
                "a cancelled command surfaces as cancelled, never as a step failure");
        }

        [Fact]
        public async Task An_error_without_a_cancel_propagates_as_itself()
        {
            var cmd = new BlockingCommand { FailSecondSet = true };
            var act = () => DiagnosticScriptRunner.RunCommandAsync(cmd, CancellationToken.None, (rd, t) => Task.FromResult(1));
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("second set failed");
            cmd.Cancelled.Should().BeFalse();
        }

        [Fact]
        public async Task A_step_reads_its_value_and_every_remaining_set_is_drained()
        {
            var cmd = new BlockingCommand { SecondSetEnds = true };
            var v = await DiagnosticScriptRunner.RunCommandAsync(cmd, CancellationToken.None, async (rd, t) =>
                await rd.ReadAsync(t) ? 42 : -1);
            v.Should().Be(42);
            cmd.Reader!.SetsVisited.Should().Be(2, "the remaining set is drained before the reader is disposed");
        }

        private sealed class BlockingCommand : DbCommand
        {
            public readonly TaskCompletionSource CancelSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Cancelled;
            public bool FailSecondSet;
            public bool SecondSetEnds;
            public BlockingReader? Reader;
            public override string CommandText { get; set; } = "EXEC dbo.blocking";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { Cancelled = true; CancelSignal.TrySetResult(); }
            public override int ExecuteNonQuery() => throw new NotSupportedException();
            public override object? ExecuteScalar() => throw new NotSupportedException();
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException("async only");
            protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct) =>
                Task.FromResult<DbDataReader>(Reader = new BlockingReader(this));
        }

        private sealed class BlockingReader : DbDataReader
        {
            private readonly BlockingCommand _cmd;
            private int _rowsLeft = 1;
            public int SetsVisited = 1;
            public BlockingReader(BlockingCommand cmd) => _cmd = cmd;
            public override Task<bool> ReadAsync(CancellationToken ct) => Task.FromResult(_rowsLeft-- > 0);
            public override bool Read() => throw new NotSupportedException("async only");

            /// <summary>Like SqlClient after the first set: the token is ignored; only Cancel() (an attention) stops it.</summary>
            public override async Task<bool> NextResultAsync(CancellationToken ct)
            {
                if (SetsVisited >= 2) return false;
                SetsVisited++;
                if (_cmd.FailSecondSet) throw new InvalidOperationException("second set failed");
                if (_cmd.SecondSetEnds) { _rowsLeft = 0; return true; }
                await _cmd.CancelSignal.Task;
                throw new InvalidOperationException("Operation cancelled by user.");
            }

            public override bool NextResult() => throw new NotSupportedException("async only");
            public override int FieldCount => 1;
            public override bool HasRows => true;
            public override bool IsClosed => false;
            public override int Depth => 0;
            public override int RecordsAffected => 0;
            public override object this[int ordinal] => 42;
            public override object this[string name] => 42;
            public override object GetValue(int ordinal) => 42;
            public override string GetName(int ordinal) => "c0";
            public override int GetOrdinal(string name) => 0;
            public override bool IsDBNull(int ordinal) => false;
            public override string GetDataTypeName(int ordinal) => "int";
            public override Type GetFieldType(int ordinal) => typeof(int);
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
            public override int GetInt32(int ordinal) => 42;
            public override long GetInt64(int ordinal) => throw new NotSupportedException();
            public override string GetString(int ordinal) => throw new NotSupportedException();
            public override IEnumerator GetEnumerator() => throw new NotSupportedException();
        }
    }
}
