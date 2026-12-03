/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Models
{
    /// <summary>One live health reading of a server, as the health poll (HealthCheckService) reads it.
    /// Each part is measured, or named as not measured with its reason (ServerHealthStatus.Unmeasured).</summary>
    public enum HealthPart
    {
        Cpu,
        Memory,
        Blocking,
        Threads,
        Deadlocks,
        TopWait
    }

    /// <summary>Where the top wait shown on the health cards came from.</summary>
    public enum TopWaitSource
    {
        /// <summary>No top wait was read this poll.</summary>
        None,
        /// <summary>SQLTriage's own stored wait-stats window (WaitStatsHistoryService): a reading of the last few minutes.</summary>
        Window,
        /// <summary>The server's cumulative totals since its last restart: not a reading of now.</summary>
        SinceRestart
    }

    /// <summary>
    /// THE ONE SET of client-visible words for the honest-online health state (lane healthcheck-online, I1/R6).
    /// Every sentence a page, report or score prints about a reading that was not measured, the connection it
    /// came over, the top wait's source and the last-seen blocking/deadlock line is here, so Adrian can change
    /// the words in one place. Plain DBA words: no "DMV" and no bare error number in a headline; the number may
    /// appear in a reason. Guard: HealthCheckHonestOnlineTests (the texts each state renders).
    /// </summary>
    public static class HealthCheckWording
    {
        // ── Connection / headline ──────────────────────────────────────────
        public const string Online = "Online";
        public const string Offline = "Offline";
        public const string UnknownConnection = "Unknown";
        public const string OnlineSomeNotMeasured = "Online - some readings not measured";

        /// <summary>What a card shows in place of a number it did not read this poll.</summary>
        public const string NotMeasured = "Not measured";

        /// <summary>"&lt;Part&gt;: not measured (&lt;reason&gt;)".</summary>
        public static string PartNotMeasured(HealthPart part, string reason) => $"{PartName(part)}: not measured ({reason})";

        public static string PartName(HealthPart part) => part switch
        {
            HealthPart.Cpu => "CPU",
            HealthPart.Memory => "Memory",
            HealthPart.Blocking => "Blocking",
            HealthPart.Threads => "Threads",
            HealthPart.Deadlocks => "Deadlocks",
            HealthPart.TopWait => "Top wait",
            _ => part.ToString()
        };

        // ── Reasons a part was not measured ────────────────────────────────
        public const string ReasonNoViewServerState = "this login lacks VIEW SERVER STATE";
        public static string ReasonNoViewServerStateNumbered(int number) => $"{ReasonNoViewServerState} (error {number})";
        public static string ReasonPermission(int number) => $"this login is not allowed to read it (error {number})";
        public static string ReasonTimedOut(int seconds) => $"the health query timed out after {seconds} s";
        public static string ReasonLockTimeout(int number) => $"waited too long for a lock (error {number})";
        public static string ReasonServerError(int number) => $"the server returned error {number}";
        public const string ReasonReadFailed = "SQLTriage could not read the answer";
        public const string ReasonNoAnswerForPart = "the server sent no answer for it";
        public const string ReasonNoCpuSample = "SQL Server has not recorded a CPU sample yet";
        public const string ReasonPoolBusy = "SQLTriage could not get a connection to this server (its own connection limit was busy)";
        public const string ReasonOwnSide = "SQLTriage could not start a connection to this server (a problem on SQLTriage's side, not the server's)";
        public const string ReasonNotConnected = "SQLTriage could not connect to this server";
        public static string ReasonConnectionLost(int number) => $"the connection to the server was lost (error {number})";

        // ── Last seen (blocking / deadlocks, from SQLTriage's own blocking history) ──
        public const string LastUnknown = "Last: Unknown";
        public static string LastAgo(string ago) => $"Last: {ago}";
        public static string LastNoneWithin(int days) => $"Last: none in the last {days} days";
        public static string LastNotRecorded(string reason) => $"Last: not recorded ({reason})";
        public const string ReasonWatchOff = "blocking history is collected only while Watch my servers is on";
        public const string ReasonLoginCannotSeeBlocking = "this login cannot see blocking";
        public const string ReasonLoginCannotSeeDeadlocks = "this login cannot see deadlocks";

        // ── Top wait source ────────────────────────────────────────────────
        public static string WaitInWindow(string waitType, decimal seconds, double minutes)
            => $"{waitType}: {seconds:F0}s in the last {minutes:F0} min";
        public static string WaitSinceRestart(string waitType, decimal seconds)
            => $"{waitType}: {seconds:F0}s since the last restart";
        public static string NoWaitInWindow(double minutes) => $"None in the last {minutes:F0} min";
        public static string WaitSourceLabel(TopWaitSource source, double? minutes) => source switch
        {
            TopWaitSource.Window => $"last {minutes ?? 0:F0} min",
            TopWaitSource.SinceRestart => "since the last restart",
            _ => ""
        };

        // ── Card details that used to print raw numbers ────────────────────
        public static string BlockingMaxDetail(decimal seconds) => $"{seconds:F0}s max";
        public static string ThreadsAvailableDetail(int available, int total) => $"{available}/{total} available";

        // ── Report Server Inventory ────────────────────────────────────────
        public const string InventoryOnlineYes = "Yes";
        public const string InventoryOnlineNo = "No";
        public const string InventoryOnlineYesSomeNotMeasured = "Yes - some readings not measured";
        public const string InventoryNotMeasuredLabel = "Readings not measured";
        /// <summary>The report's existing empty-value mark (a measured part with no value), moved here unchanged.</summary>
        public const string NoValue = "—";   // voice-lint:allow the Server Inventory's pre-existing empty-value placeholder, unchanged

        // ── Executive Resource dimension ───────────────────────────────────
        public static string ResourceNotMeasuredSummary(IEnumerable<HealthPart> parts)
        {
            var names = new List<string>();
            foreach (var p in parts) names.Add(p == HealthPart.Cpu ? "CPU" : PartName(p).ToLowerInvariant());
            var list = names.Count <= 1 ? string.Concat(names)
                : string.Join(", ", names.GetRange(0, names.Count - 1)) + " and " + names[^1];
            // No "the server answered": on our own pre-open failure (critic C1) the server was never asked (gate finding 1).
            if (list.Length == 0) return "Some readings were not measured this poll.";
            return $"{char.ToUpperInvariant(list[0])}{list[1..]} {(names.Count == 1 ? "was" : "were")} not measured this poll.";
        }
        public const string ResourceNotMeasuredTooltip =
            "Nothing is claimed about this server's resource saturation: the score needs CPU, memory and threads, "
            + "and at least one of them was not read this poll. The dimension is excluded from the score, not assumed fine.";
    }
}
