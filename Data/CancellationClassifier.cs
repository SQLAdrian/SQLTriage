/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace SQLTriage.Data
{
    /// <summary>
    /// Pure decision: does a caught <see cref="Microsoft.Data.SqlClient.SqlException"/> message denote
    /// that the query was CANCELLED (the user navigated away), as opposed to a genuine server-side error?
    ///
    /// <para><b>The defect this closes.</b> The dashboard's per-panel catch
    /// (<c>DynamicDashboard.IsCancellationException</c>) used to also treat any message containing
    /// "severe error" as a cancellation. But SQL Server's own KILL / abort message —
    /// <c>"A severe error occurred on the current command. The results, if any, should be discarded."</c>
    /// — contains exactly that phrase, so a genuine server-side KILL was swallowed as a user cancel: no
    /// <c>_panelErrors</c> entry, no "Data Load Warnings" banner, only a Debug-level log line. A real
    /// cancellation is already signalled two honest ways — the <see cref="System.Threading.CancellationToken"/>
    /// (checked first by the caller) and SqlClient's own "Operation cancelled by user" message — so
    /// "severe error" is NOT a cancellation signal and must fall through to the real error handler.</para>
    ///
    /// <para>Extracted so the decision can be tested exhaustively without constructing a
    /// <c>SqlException</c> (no public constructor) or running a live KILL, mirroring
    /// <see cref="DashboardDatabaseResolver"/>.</para>
    /// </summary>
    public static class CancellationClassifier
    {
        /// <summary>
        /// True only for SqlClient messages that specifically denote a cancellation. Deliberately does
        /// NOT match "severe error" (the server-side KILL / abort phrase) — see the type remarks.
        /// </summary>
        public static bool IsCancellationMessage(string? message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            return message.Contains("Operation cancelled", StringComparison.OrdinalIgnoreCase)
                || message.Contains("cancelled by user", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// INVARIANT (K5, lane antigravity-waves-1-7-land): <b>a cancelled read is not a failure.</b> When the
        /// operation's token is cancelled, no catch logs a failure, marks a record Failed, shows an error or retries;
        /// it rethrows or returns quietly. Every catch that can see a cancellation decides through THIS function,
        /// as a filter placed before the failure catch:
        /// <c>catch (Exception ex) when (CancellationClassifier.IsCancelled(ex, ct)) { CancellationClassifier.LogCoincident(log, ex); throw; }</c>
        /// with <c>ct</c> the token the call used (a parameter, a local captured before the first await, or a
        /// readonly field). The census that enumerates every catch clause from the syntax trees and goes red when a
        /// failure catch has no such guard is <c>CancelledReadLoggedAsFailureCensusTests</c>.
        ///
        /// <para><b>The rule, in order.</b> (1) <paramref name="ct"/> is cancelled: true for ANY exception type. A
        /// cancel reaches a catch as OperationCanceledException, as a SqlException (error 0 "Operation cancelled by
        /// user", 3980, or a -2 that raced the cancel), or as the InvalidOperationException / ObjectDisposedException
        /// a reader or connection closed by the cancel throws. A real failure that happens to coincide is also
        /// treated as the cancel; the guard body records its type at Debug with <see cref="LogCoincident"/>.
        /// (2) <paramref name="ct"/> is NOT cancelled: an OperationCanceledException or TaskCanceledException is
        /// false (it came from a linked timeout token, which is a failure and is logged as a timeout); a SqlException
        /// whose message passes <see cref="IsCancellationMessage"/> is true (another caller cancelled the command);
        /// otherwise InnerException is walked, and an AggregateException is a cancellation only when it holds at
        /// least one exception and EVERY one of them is (a real failure beside a cancel stays a failure); else
        /// false. A server-side KILL ("A severe error occurred") with the token not cancelled is false.</para>
        ///
        /// <para>Pure: it reads its arguments and writes nothing. Tests: <c>CancellationClassifierTests</c>.</para>
        /// </summary>
        public static bool IsCancelled(Exception? ex, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return true;
            return IsCancellationShape(ex, 0);
        }

        /// <summary>How deep <see cref="IsCancellationShape"/> walks inner exceptions before it answers false.</summary>
        private const int MaxWalkDepth = 16;

        /// <summary>Rule (2) of <see cref="IsCancelled"/>: does the exception itself say "cancelled", with no token to ask?</summary>
        private static bool IsCancellationShape(Exception? ex, int depth)
        {
            if (ex is null || depth > MaxWalkDepth) return false;

            // TaskCanceledException derives from OperationCanceledException. With the caller's token NOT cancelled
            // this is a linked timeout firing: a failure, so the timeout catch that follows the guard reports it.
            if (ex is OperationCanceledException) return false;

            if (ex is Microsoft.Data.SqlClient.SqlException sqlEx && IsCancellationMessage(sqlEx.Message)) return true;

            if (ex is AggregateException aggregate)
            {
                if (aggregate.InnerExceptions.Count == 0) return false;
                foreach (var inner in aggregate.InnerExceptions)
                    if (!IsCancellationShape(inner, depth + 1)) return false;
                return true;
            }

            return IsCancellationShape(ex.InnerException, depth + 1);
        }

        /// <summary>
        /// For <see cref="LogCoincident"/> only, with the token already known cancelled: is the exception the cancel
        /// itself and nothing else? An OperationCanceledException, an exception <see cref="IsCancellationShape"/>
        /// accepts, or an AggregateException that holds at least one exception and ONLY such exceptions.
        /// </summary>
        private static bool IsTheCancelItself(Exception ex, int depth)
        {
            if (depth > MaxWalkDepth) return false;
            if (ex is OperationCanceledException || IsCancellationShape(ex, depth)) return true;
            if (ex is not AggregateException aggregate || aggregate.InnerExceptions.Count == 0) return false;
            foreach (var inner in aggregate.InnerExceptions)
                if (inner is null || !IsTheCancelItself(inner, depth + 1)) return false;
            return true;
        }

        /// <summary>
        /// The Debug line a K5 guard body writes (see <see cref="IsCancelled"/>): when the token was cancelled and
        /// the exception caught is NOT itself a cancellation, a real failure may have coincided with the cancel. It
        /// is not reported as a failure (the caller left), and it is not dropped without a trace either: its type
        /// goes to the log at Debug, never Warning. An OperationCanceledException, or a SqlException that says
        /// "cancelled by user", is the cancel itself and writes nothing; so is an AggregateException that holds
        /// nothing but those (A1-G13: a pure cancel must not leave a "coincided" line). With no <paramref name="log"/> the line goes
        /// to the process log (Serilog), so a caller that holds no ILogger passes null and stays inside the rule.
        /// </summary>
        public static void LogCoincident(ILogger? log, Exception? ex, [CallerMemberName] string member = "")
        {
            if (ex is null || IsTheCancelItself(ex, 0)) return;

            const string Template =
                "[{Member}] Cancelled: a {ExceptionType} was raised while the operation's token was cancelled. "
                + "It is treated as the cancellation and is not reported as a failure.";
            var type = ex.GetType().FullName;
            if (log != null) log.LogDebug(ex, Template, member, type);
            else Serilog.Log.Debug(ex, Template, member, type);
        }
    }
}
