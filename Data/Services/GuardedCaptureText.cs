/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System.Globalization;

namespace SQLTriage.Data.Services;

/// <summary>
/// EVERY client-visible string of lane change-plan-4 (opt-in data profiling and the guarded Extended Events capture): the
/// two switches on the Servers page, the client note, the six explanation lines and the named states of the Before/after
/// Adrian for approval, so an approved edit is a diff of this file only.
/// <para>ALWAYS COMPILED, unlike the change plan it serves: the Servers page names the two switch labels inside an
/// <c>@if (BuildModules.Reports.ChangePlan)</c> branch, and dead Razor code must still bind. So nothing here names a gated
/// type or a gated route (CommunityAssemblyGatedNeedleCensusTests): the help text says "the Extended Events page", not its
/// route. ChangeVerificationText (gated) forwards to these members.</para>
/// </summary>
public static class GuardedCaptureText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string N(double v, int decimals) => v.ToString("N" + decimals, Inv);

    // ── Q1: the two switches (Servers page, edit dialog, full edition only). L4: the switch applies to every server in
    //    the connection record. H8: the Extended Events switch also needs No-Pants mode at check time. ──

    public const string ProfileDataLabel = "Allow data profiling on every server in this connection";
    public const string ProfileDataHelp =
        "During change plan checks, SQLTriage reads the length of the longest value and the share of empty values in large text columns in the plan's databases. It reads small tables in full. For larger tables it uses statistics or a small sample instead. It never reads or keeps the values themselves. It does not start when the server is busy, and it stops if the server gets busy.";
    public const string XeCaptureLabel = "Allow a short Extended Events session on every server in this connection";
    public const string XeCaptureHelp =
        "During each change plan check (about 2 minutes), SQLTriage creates an Extended Events session named SQLTriage_cp4_ followed by its expiry time. It records the timings of the 10 statements that used the most time when the baseline was taken, and the spills and recompiles in the plan's databases, then removes the session. It records no query text. It runs only while No-Pants mode is on. It does not start when the server is busy, and it stops if the server gets busy. If SQLTriage stops unexpectedly, the next check on that server removes the session, or the DBA can remove it on the Extended Events page.";

    // ── Q2: what clients are told (a note in the Before/after report) ──

    public const string ClientNote =
        "Data profiling and the Extended Events session are off unless your DBA turns them on for this server. When they are on, SQLTriage measures only shapes: the length of the longest value and the share of empty values in a column, and timings for queries. No data value and no query text leaves your server or appears in a report.";

    // ── Q3: metric names in the report table (worked example layout) ──

    public static string XeQueryDurationName(string? database, string? hash) => $"Query {hash} in {database}: average time (Extended Events)";
    public static string XeQueryCpuName(string? database, string? hash) => $"Query {hash} in {database}: average CPU (Extended Events)";
    public static string XeSpillsName(string? database) => database is null ? "Spills to tempdb per minute" : $"Spills to tempdb in {database} per minute";
    public static string XeRecompilesName(string? database) => database is null ? "Recompiles per minute" : $"Recompiles in {database} per minute";
    public const string XeQueryListNote =
        "Extended Events rows follow the 10 statements with the most elapsed time in the plan cache of the plan's databases when the baseline was taken.";

    // ── Q3: the six explanation lines (used only under a Regressed row). Lines 5 and 6 (stage B1b) are below. ──

    public static string XeDurationLine(string? database, double ratio, double before, double after, double runs) =>
        $"A query in {database} now takes {N(ratio, 1)} times as long on average. It took {N(before, 0)} ms before and {N(after, 0)} ms after, over {N(runs, 0)} runs.";
    public static string XeCpuLine(string? database, double ratio, double before, double after, double runs) =>
        $"A query in {database} now uses {N(ratio, 1)} times as much CPU on average. It used {N(before, 0)} ms before and {N(after, 0)} ms after, over {N(runs, 0)} runs.";
    public static string XeSpillsLine(string? database, double before, double after) =>
        $"Queries in {database} spill to tempdb more often. That was {N(before, 1)} a minute before and {N(after, 1)} a minute after.";
    public static string XeRecompilesLine(string? database, double before, double after) =>
        $"Statements in {database} recompile more often. That was {N(before, 1)} a minute before and {N(after, 1)} a minute after.";

    // ── Q3: the states (shown instead of a number) ──

    public const string NotOptedInProfiling = "Not captured: this server has not allowed data profiling.";
    public const string NotOptedInXe = "Not captured: this server has not allowed the Extended Events session.";
    public const string NoPantsOff = "Not captured: No-Pants mode was off.";
    public const string NoDatabase = "Not captured: this plan changes no database.";

    /// <summary>The guard refused to start. <paramref name="reading"/> is the reading that was over its limit, e.g. "SQL CPU 91%".</summary>
    public static string GuardRefused(string reading) => $"Not measured: the server was busy ({reading}), so SQLTriage did not start.";
    /// <summary>The guard stopped the capture. <paramref name="reading"/> is the reading that tripped.</summary>
    public static string GuardStopped(string reading) => $"Stopped early: the server got busy ({reading}), so SQLTriage stopped and removed its session.";
    public static string SqlCpuReading(double percent) => $"SQL CPU {N(percent, 0)}%";
    public static string RunnableReading(double perScheduler) => $"{N(perScheduler, 1)} runnable tasks a scheduler";
    public static string ActiveReading(int requests) => $"{requests.ToString(Inv)} active requests";

    /// <summary>NEW (not in the 7ddec331 draft; goes to Adrian with the rest): the guard could not read the load (M12: an
    /// unreadable guard refuses).</summary>
    public const string GuardUnreadable = "Not measured: SQLTriage could not read the server's load, so it did not start.";
    /// <summary>NEW (not in the draft): the load read failed while the session ran; the guard stops rather than run blind.</summary>
    public const string GuardUnreadableStopped = "Stopped early: SQLTriage could not read the server's load, so it stopped and removed its session.";

    public const string NoXePermission = "Not measured: the login cannot create an Extended Events session.";
    public const string NoTablePermission = "Not measured: the login cannot read this table.";
    public const string EventsDropped = "Some events were dropped, so these counts are lower than what really happened.";
    /// <summary>The measured minimum with the dropped-events state (the state replaces the verdict, never the number).</summary>
    public static string EventsDroppedWith(string measured) => measured + ". " + EventsDropped;
    public const string EstimatedNotCompared = "Estimated, not compared.";
    /// <summary>NEW (lane bundle-xe-ring-buffer-panels, ruling R2 option b): a sampled Extended Events average with the exact run
    /// count from the histogram session and its sampling rate.</summary>
    public static string XeSampledValue(string valueWithUnit, double runs, int sampleEvery) =>
        $"{valueWithUnit} ({runs.ToString("N0", CultureInfo.InvariantCulture)} runs; average of 1 run in every {sampleEvery})";
    /// <summary>NEW (lane bundle-xe-ring-buffer-panels): the query ran, but no run fell in the 1-in-k sample.</summary>
    public static string XeQueryNotSampled(double runs, int sampleEvery) =>
        $"Not measured: this query ran {runs.ToString("N0", CultureInfo.InvariantCulture)} times, but none of its runs fell in the 1-in-{sampleEvery} sample.";

    /// <summary>NEW (not in the draft): a frozen query that did not run in this check's window.</summary>
    public const string XeQueryDidNotRun = "Not measured: this query did not run during the check.";
    /// <summary>NEW (not in the draft): the baseline froze no query to follow (it found none in the plan cache, or did not run).</summary>
    public const string XeNoFrozenQueries = "Not measured: the baseline found no query to follow.";
    /// <summary>NEW (not in the draft): the session was created but its events could not be read back.</summary>
    public const string XeReadFailed = "Not measured: SQLTriage could not read the Extended Events session back.";
    /// <summary>NEW in stage B1b (d), goes to Adrian: the start phase used its whole time budget, so no session was created.</summary>
    public const string XeOutOfTime = "Not measured: SQLTriage ran out of time to start the Extended Events session, so it did not start.";

    // ── Stage B1b: data profiling (R6, R8, H9, M1, M12, M13). Every string below marked NEW goes to Adrian. ──

    /// <summary>Row names (Q3 worked example "Longest value in dbo.Notes.Body"; B1b adds the database, as the Extended Events
    /// rows do, because two databases can hold the same schema.table.column). <paramref name="obj"/> null = a database-wide or
    /// capture-wide state row.</summary>
    public static string ProfiledMaxLengthName(string? database, string? obj) =>
        obj is not null ? $"Longest value in {obj} ({database})" : database is null ? "Longest value, large text columns" : $"Longest value, large text columns in {database}";
    /// <summary>NEW: the null-share row name.</summary>
    public static string ProfiledNullPercentName(string? database, string? obj) =>
        obj is not null ? $"Empty values in {obj} ({database})" : database is null ? "Empty values, large text columns" : $"Empty values, large text columns in {database}";

    /// <summary>A profiled value with its method (Q3: "120 characters, exact", "at least 200, from statistics"). Longest
    /// length from statistics or a sample is a minimum ("at least"); a share of empty values from them is an estimate
    /// ("about"), because a sample or a histogram can over- or under-count NULLs.</summary>
    public static string ProfiledValue(bool maxLength, double v, string? method, bool bytes)
    {
        var unit = bytes ? "bytes" : "characters";
        if (maxLength)
            return method switch
            {
                "statistics" => $"at least {N(v, 0)} {unit}, from statistics",
                "sample" => $"at least {N(v, 0)} {unit}, from a sample",
                _ => $"{N(v, 0)} {unit}, exact",
            };
        return method switch
        {
            "statistics" => $"about {N(v, 1)}% empty, from statistics",
            "sample" => $"about {N(v, 1)}% empty, from a sample",
            _ => $"{N(v, 1)}% empty, exact",
        };
    }

    /// <summary>Q3 line 5 (approved; the bytes form is NEW, for varbinary columns).</summary>
    public static string ProfiledShorterLine(string? obj, double before, double after, bool bytes) => bytes
        ? $"The longest value in {obj} got shorter: {N(before, 0)} bytes before, {N(after, 0)} after. Values may have been cut off."
        : $"The longest value in {obj} got shorter: {N(before, 0)} characters before, {N(after, 0)} after. Values may have been cut off.";
    /// <summary>Q3 line 6 (approved).</summary>
    public static string ProfiledEmptierLine(string? obj, double before, double after) =>
        $"More values in {obj} are empty: {N(before, 1)}% before, {N(after, 1)}% after. Data may have been lost.";

    /// <summary>NEW: the note above the table when profiled rows are present.</summary>
    public const string ProfilingNote =
        "Data profiling rows show shapes only. A row is judged only when both readings are exact, from a full read of a small table. A reading from statistics or a sample is shown, but given no verdict.";
    /// <summary>NEW (critic M13): the Regressed block of a profiled row. No plan step changes a column's contents.</summary>
    public const string NoStepChangesColumn = "No step in this plan changes this column, so SQLTriage names none.";

    /// <summary>NEW: the profiling side of the guard's stop (the Extended Events form says "removed its session").</summary>
    public static string ProfilingStopped(string reading) => $"Stopped early: the server got busy ({reading}), so SQLTriage stopped reading.";
    /// <summary>NEW: the guard (or the own-CPU read) could not be read while profiling ran.</summary>
    public const string ProfilingUnreadableStopped = "Stopped early: SQLTriage could not read the server's load, so it stopped reading.";
    /// <summary>NEW (R6 caps): the 60-second budget ran out before this column.</summary>
    public const string ProfilingOutOfTime = "Not measured: data profiling reached its time limit for this check before this column.";
    /// <summary>NEW (R6 caps): profiling's own CPU on the server reached its limit before this column.</summary>
    public const string ProfilingOutOfCpu = "Not measured: data profiling reached its CPU limit for this check before this column.";
    /// <summary>NEW (critic H9): a sample that read no row.</summary>
    public const string SampleNoRows = "Not measured: the sample returned no rows.";
    /// <summary>NEW: an exact read of a table with no rows (no longest value, no share).</summary>
    public const string TableHasNoRows = "Not measured: the table has no rows.";
    /// <summary>NEW: the plan's databases hold no column of the kinds profiled.</summary>
    public const string NoColumnsToProfile = "Not measured: the plan's databases have no large text column to profile.";
    /// <summary>NEW: the baseline froze no column (profiling was off, refused, or found none), so a check has none to follow.</summary>
    public const string BaselineFoundNoColumns = "Not measured: the baseline found no column to profile.";
    /// <summary>NEW: a frozen column is no longer in its table.</summary>
    public const string ColumnNotFound = "Not measured: this column is not in the database now.";
}
