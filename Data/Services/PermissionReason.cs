/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Text.RegularExpressions;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// I1 truthful refusal (lane bundle-client-reported-sqltriage-bugs, D1): THE one place that turns a SQL permission refusal
    /// (Msg 300, 262 or 297) into the permission it names. Msg 300's text is "&lt;permission&gt; permission was denied on
    /// object ..., database ..." and Msg 262's is "&lt;permission&gt; permission denied in database ..."; Msg 297 ("The user
    /// does not have permission to perform this action.") names none. A login is told it lacks VIEW SERVER STATE only when
    /// the refusal NAMES a server-state permission; a database-state refusal says so, and a refusal that names nothing says
    /// a required permission was denied. Until this lane two callers mapped every Msg 300 to VIEW SERVER STATE without
    /// reading the message (client report, 19 Oct: a sysadmin told it lacked it).
    ///
    /// <para>Callers: <c>CheckExecutionService.TryMapExpectedConditionSkip</c>, <c>FixHints.For</c>, <c>FixHints.ForSqlError</c> and
    /// <c>HealthCheckService.ReasonForServerError</c>. Guards: <c>PermissionReasonTests</c> (unit) and
    /// <c>PermissionReasonLiveTests</c> (live refusals under EXECUTE AS on the test instances).</para>
    /// </summary>
    public static class PermissionReason
    {
        public const string ServerState = "VIEW SERVER STATE permission required";
        public const string ServerPerformanceState = "VIEW SERVER PERFORMANCE STATE permission required";
        public const string DatabaseState = "VIEW DATABASE STATE permission required in a database the check reads";
        public const string DatabasePerformanceState = "VIEW DATABASE PERFORMANCE STATE permission required in a database the check reads";
        public const string Unnamed = "the connecting login lacks a required permission";

        private static readonly Regex StatePermission = new(
            @"\b(?<perm>VIEW\s+(?:SERVER|DATABASE)(?:\s+(?:PERFORMANCE|SECURITY))?\s+STATE)\s+permission\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The VIEW ... STATE permission the refusal text names, upper case with single spaces; null when none.</summary>
        public static string? NamedPermission(string? message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            var m = StatePermission.Match(message);
            return m.Success ? Regex.Replace(m.Groups["perm"].Value, @"\s+", " ").ToUpperInvariant() : null;
        }

        /// <summary>True only when the refusal names VIEW SERVER STATE or VIEW SERVER PERFORMANCE STATE (both granted by
        /// VIEW SERVER STATE). Named Is* on purpose: DataExceptionTextCensusTests trusts a product static bool Is* method as a
        /// classifier, so FixHints.For can hand it a SqlException's text and pass on only the bool. It must stay a pure
        /// classifier: never store or return its argument.</summary>
        public static bool IsServerStateRefusal(string? message) =>
            NamedPermission(message) is "VIEW SERVER STATE" or "VIEW SERVER PERFORMANCE STATE";

        /// <summary>The reason sentence for a refusal's text: one of this class's constants, never the server's words.</summary>
        public static string ReasonFor(string? message) => NamedPermission(message) switch
        {
            "VIEW SERVER STATE" => ServerState,
            "VIEW SERVER PERFORMANCE STATE" => ServerPerformanceState,
            "VIEW DATABASE STATE" => DatabaseState,
            "VIEW DATABASE PERFORMANCE STATE" => DatabasePerformanceState,
            _ => Unnamed,
        };
    }
}
