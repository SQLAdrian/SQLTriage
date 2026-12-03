/* In the name of God, the Merciful, the Compassionate */

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SQLTriage.Data;
using Xunit;

namespace SQLTriage.Tests
{
    /// <summary>
    /// Exhaustive coverage of <see cref="CancellationClassifier.IsCancellationMessage"/>, the seam
    /// extracted from a live-verify-proved defect: <c>DynamicDashboard.IsCancellationException</c> once
    /// classified any SqlException message containing "severe error" as a user cancellation. SQL
    /// Server's KILL / abort message carries exactly that phrase
    /// ("A severe error occurred on the current command. The results, if any, should be discarded."),
    /// so a genuine server-side KILL was swallowed silently — no <c>_panelErrors</c> entry and no
    /// "Data Load Warnings" banner. The load-bearing assertion below is that the KILL message is NOT a
    /// cancellation; if the "severe error" match is ever re-added, this test goes red.
    ///
    /// <para><b>K5 (lane antigravity-waves-1-7-land): the shape table of <c>CancellationClassifier.IsCancelled</c>
    /// and <c>LogCoincident</c>.</b> One row per shape of the brief's table, each through the PRODUCT function (no
    /// local copy of the rule). The two members are reached by reflection so that this file also compiles against a
    /// product that does not declare them yet: there the rows fail by assertion ("is not declared"), which is the
    /// red the red-first step wants, not a build error. The SqlClient shapes (error 0 text, 3980, -2) are BELIEVED
    /// from SqlClient's documented behaviour; the lane's gate proves them with a live cancel.</para>
    /// </summary>
    public class CancellationClassifierTests
    {
        [Theory]
        // The KILL / abort message — the exact defect. MUST NOT be treated as a cancellation.
        [InlineData("A severe error occurred on the current command. The results, if any, should be discarded.", false)]
        [InlineData("A severe error occurred", false)]
        // Genuine SqlClient cancellation messages.
        [InlineData("Operation cancelled by user.", true)]
        [InlineData("A command was cancelled by user request", true)]
        // Ordinary errors and empties are never cancellations.
        [InlineData("Invalid object name 'dbo.sqlwatch_logger_perf_os_wait_stats'.", false)]
        [InlineData("Cannot open database \"SQLWATCH\" requested by the login.", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void ClassifiesMessages(string? message, bool expected)
            => Assert.Equal(expected, CancellationClassifier.IsCancellationMessage(message));

        // ── K5: IsCancelled(ex, ct) ──────────────────────────────────────────────────────────────────────

        private const string SevereThenCancelled =
            "A severe error occurred on the current command.  The results, if any, should be discarded.\r\nOperation cancelled by user.";

        private const string SevereOnly =
            "A severe error occurred on the current command.  The results, if any, should be discarded.";

        private static Exception? Shape(string shape) => shape switch
        {
            "null" => null,
            "oce" => new OperationCanceledException(),
            "task-cancelled" => new TaskCanceledException(),
            "sql-0-cancelled-by-user" => Sql(0, "Operation cancelled by user."),
            "sql-0-severe-then-cancelled" => Sql(0, SevereThenCancelled),
            "sql-0-severe-kill" => Sql(0, SevereOnly),
            "sql-3980-abort-signal" => Sql(3980, "The request failed to run because the batch is aborted, this can be caused by abort signal sent from client, or another request is running in the same session, which makes the session busy."),
            "sql-minus-2-timeout" => Sql(-2, "Execution Timeout Expired.  The timeout period elapsed prior to completion of the operation or the server is not responding."),
            "sql-208-invalid-object" => Sql(208, "Invalid object name 'dbo.missing'."),
            "invalid-operation-reader-closed" => new InvalidOperationException("Invalid attempt to call Read when reader is closed."),
            "object-disposed" => new ObjectDisposedException("SqlConnection"),
            "io" => new IOException("disk"),
            "aggregate-of-oce" => new AggregateException(new OperationCanceledException()),
            "aggregate-of-sql-cancel" => new AggregateException(Sql(0, "Operation cancelled by user.")),
            "aggregate-sql-cancel-and-real-failure" => new AggregateException(Sql(0, "Operation cancelled by user."), new IOException("disk")),
            "aggregate-empty" => new AggregateException(),
            "aggregate-of-oce-and-sql-cancel" => new AggregateException(new TaskCanceledException(), Sql(0, "Operation cancelled by user.")),
            "aggregate-oce-and-real-failure" => new AggregateException(new OperationCanceledException(), new IOException("disk")),
            "wrapped-sql-cancel" => new InvalidOperationException("read failed", Sql(0, "Operation cancelled by user.")),
            "wrapped-real-failure" => new InvalidOperationException("read failed", new IOException("disk")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "no such shape"),
        };

        private static Microsoft.Data.SqlClient.SqlException Sql(int number, string message)
            => SqlExceptionTestFactory.Create(number, errorClass: 11, state: 1, lineNumber: 0, server: "srv", message: message);

        private static bool IsCancelled(Exception? ex, CancellationToken ct)
        {
            var method = typeof(CancellationClassifier).GetMethod(
                "IsCancelled", BindingFlags.Public | BindingFlags.Static, binder: null,
                types: new[] { typeof(Exception), typeof(CancellationToken) }, modifiers: null);
            Assert.True(method != null,
                "CancellationClassifier.IsCancelled(Exception, CancellationToken) is not declared: the one shared decision "
                + "every catch that can see a cancellation must ask (K5) does not exist in this product.");
            return (bool)method!.Invoke(null, new object?[] { ex, ct })!;
        }

        [Theory]
        // Rule 1: the operation's token IS cancelled -> quiet, whatever the exception type.
        [InlineData("oce", true, true)]
        [InlineData("task-cancelled", true, true)]
        [InlineData("sql-0-cancelled-by-user", true, true)]
        [InlineData("sql-0-severe-then-cancelled", true, true)]
        [InlineData("sql-3980-abort-signal", true, true)]
        [InlineData("sql-minus-2-timeout", true, true)]              // a timeout that raced the cancel
        [InlineData("sql-208-invalid-object", true, true)]           // a real failure that coincided: quiet + LogCoincident
        [InlineData("invalid-operation-reader-closed", true, true)]
        [InlineData("object-disposed", true, true)]
        [InlineData("aggregate-of-oce", true, true)]
        [InlineData("null", true, true)]
        // Rule 2: the token is NOT cancelled.
        [InlineData("oce", false, false)]                            // a linked timeout token fired: a failure, logged as a timeout
        [InlineData("task-cancelled", false, false)]
        [InlineData("sql-minus-2-timeout", false, false)]            // a timeout is a failure
        [InlineData("sql-0-severe-kill", false, false)]              // a server-side KILL is a failure
        [InlineData("sql-0-cancelled-by-user", false, true)]         // another caller cancelled the command: quiet
        [InlineData("sql-0-severe-then-cancelled", false, true)]
        [InlineData("sql-208-invalid-object", false, false)]
        [InlineData("invalid-operation-reader-closed", false, false)]
        [InlineData("object-disposed", false, false)]
        [InlineData("io", false, false)]
        [InlineData("wrapped-sql-cancel", false, true)]              // InnerException is walked
        [InlineData("wrapped-real-failure", false, false)]
        [InlineData("aggregate-of-oce", false, false)]
        [InlineData("aggregate-of-sql-cancel", false, true)]
        [InlineData("aggregate-sql-cancel-and-real-failure", false, false)] // a real failure beside a cancel stays a failure
        [InlineData("aggregate-empty", false, false)]
        [InlineData("null", false, false)]
        public void IsCancelled_follows_the_shape_table(string shape, bool tokenCancelled, bool expected)
        {
            using var cts = new CancellationTokenSource();
            if (tokenCancelled) cts.Cancel();

            Assert.Equal(expected, IsCancelled(Shape(shape), cts.Token));
        }

        [Fact]
        public void IsCancelled_asks_the_token_it_is_given_and_no_other()
        {
            using var callers = new CancellationTokenSource();
            using var other = new CancellationTokenSource();
            other.Cancel();
            var failure = Shape("sql-208-invalid-object");

            Assert.False(IsCancelled(failure, callers.Token), "another token being cancelled must not make this caller's failure quiet");
            Assert.True(IsCancelled(failure, other.Token));
            Assert.False(IsCancelled(failure, CancellationToken.None));
        }

        [Fact]
        public void IsCancelled_ends_on_a_cycle_free_chain_deeper_than_its_walk()
        {
            Exception chain = new IOException("root");
            for (var i = 0; i < 64; i++) chain = new InvalidOperationException("level " + i, chain);

            Assert.False(IsCancelled(chain, CancellationToken.None));
        }

        // ── K5: LogCoincident(log, ex) ───────────────────────────────────────────────────────────────────

        private static void LogCoincident(ILogger log, Exception? ex)
        {
            var method = typeof(CancellationClassifier).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SingleOrDefault(m => m.Name == "LogCoincident");
            Assert.True(method != null,
                "CancellationClassifier.LogCoincident(ILogger, Exception) is not declared: a K5 guard body has nothing to "
                + "record a coinciding real failure with, so it would be dropped without a trace.");
            var parameters = method!.GetParameters();
            Assert.True(parameters.Length >= 2 && parameters[0].ParameterType == typeof(ILogger) && parameters[1].ParameterType == typeof(Exception),
                "LogCoincident's first two parameters are (ILogger, Exception)");
            var args = new object?[parameters.Length];
            args[0] = log;
            args[1] = ex;
            for (var i = 2; i < parameters.Length; i++) args[i] = "TheCallingMember";
            method.Invoke(null, args);
        }

        [Theory]
        [InlineData("sql-208-invalid-object", "Microsoft.Data.SqlClient.SqlException")]
        [InlineData("invalid-operation-reader-closed", "System.InvalidOperationException")]
        [InlineData("object-disposed", "System.ObjectDisposedException")]
        [InlineData("sql-minus-2-timeout", "Microsoft.Data.SqlClient.SqlException")]
        [InlineData("aggregate-sql-cancel-and-real-failure", "System.AggregateException")]   // A1-G13: a real failure beside the cancel still leaves its line
        [InlineData("aggregate-oce-and-real-failure", "System.AggregateException")]
        public void LogCoincident_writes_one_Debug_line_naming_the_type_and_nothing_louder(string shape, string expectedType)
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<CancellationClassifierTests>();

            LogCoincident(log, Shape(shape));

            var entry = Assert.Single(log.Entries);
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, entry.Level);
            Assert.Contains(expectedType, entry.Message, StringComparison.Ordinal);
            Assert.Contains("TheCallingMember", entry.Message, StringComparison.Ordinal);
            Assert.NotNull(entry.Exception);
        }

        [Theory]
        [InlineData("oce")]
        [InlineData("task-cancelled")]
        [InlineData("sql-0-cancelled-by-user")]
        [InlineData("sql-0-severe-then-cancelled")]
        [InlineData("aggregate-of-sql-cancel")]
        [InlineData("aggregate-of-oce")]                 // A1-G13: an aggregate that holds only cancellations is the cancel
        [InlineData("aggregate-of-oce-and-sql-cancel")]
        [InlineData("null")]
        public void LogCoincident_writes_nothing_when_the_exception_is_the_cancel_itself(string shape)
        {
            var log = new SqldbaUploadTestKit.RecordingLogger<CancellationClassifierTests>();

            LogCoincident(log, Shape(shape));

            Assert.Empty(log.Entries);
        }
    }
}
