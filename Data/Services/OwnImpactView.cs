/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// critic ruling C2-15's ONE text, with C1-08, C1-10, C2-04, M1, R8, R9, SB-11/R13 and RB1-1). What the Scheduler Health card
// "SQLTriage's own impact" and the collection report's ownImpact read: each enabled server's own_impact_hourly rows of the last
// 24 hours, through HistoricalPerformanceService.TryGetOwnImpactHours (a HistoryRead), in BOTH hosts, so a desktop that stands
// down shows the rows the service measured (C1-10).
//
// INVARIANTS:
//  - Every share reads "at least" (M1, R9): the figures are floors.
//  - A store that could not be read says so; it never shows 0% or "nothing measured" (I1, C1-10).
//  - The red line follows state_after of the newest stored row, never this host's governor (C2-04), and only while that row's
//    hour ended at most 2 hours ago; an older row states its age and "was over" (FR-5, row S17m).
//  - The slowed line names the real numbers: N of M checks and the deadlock read at half rate (RB1-1).
// Tests: OwnImpactViewTests (the card), CollectionReportTests (the report). The card's store read is registered in
// RbacPageGateCensusTests.IlReviewedMembers (C2-09).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>One server's stored own-impact hours of the last 24 hours: the newest row, and the measured hours' sum.
    /// <see cref="CouldNotRead"/> when the store failed or is absent (never shown as 0%).</summary>
    internal sealed record OwnImpactServerView(string Server, bool CouldNotRead, OwnImpactHourRow? Newest, int DayHours, double? DaySharePercent);

    /// <summary>What the card's lines depend on beside the rows: the ceiling keys (read by the governor's own readers) and N of
    /// M from the loaded definitions, and whether the community switch lets the sampler run.</summary>
    internal sealed record OwnImpactSettings(int CeilingPercent, int MinMachinePercent, bool SlowAtCeiling, int Slowable, int Enabled, bool SwitchOn);

    /// <summary>One server on the card: its lines, and whether its newest row is over the ceiling (the red line).</summary>
    internal sealed record OwnImpactCardEntry(string Server, IReadOnlyList<string> Lines, bool Over);

    internal static class OwnImpactView
    {
        /// <summary>M1, R9: the word before every share shown.</summary>
        internal const string AtLeast = "at least ";

        /// <summary>C1-10: a store that could not be read (never 0%, never "nothing stored").</summary>
        internal const string CouldNotReadText = "could not read the stored hours just now (the application log has the reason)";

        /// <summary>R8 (M4): the top statements' label.</summary>
        internal const string PlanCacheLabel =
            "Its top statements, seen in the plan cache (the same text run by another SQLTriage install counts too):";

        /// <summary>R8, S12: no statement of SQLTriage's in the plan cache, which plan cache pressure can cause.</summary>
        internal const string NoStatementsLine =
            "Top statements: " + OwnImpactMath.NoStatementText + " (the plan cache may have dropped them).";

        internal static readonly TimeSpan Window = TimeSpan.FromHours(24);

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ── Reading ─────────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>The rows of <paramref name="server"/> whose hour starts in the 24 hours to <paramref name="nowUtc"/>.</summary>
        internal static OwnImpactServerView Read(HistoricalPerformanceService? store, string server, DateTime nowUtc)
        {
            if (store is null) return new OwnImpactServerView(server, true, null, 0, null);
            var read = store.TryGetOwnImpactHours(server, nowUtc - Window, nowUtc);
            return read.CouldNotRead ? new OwnImpactServerView(server, true, null, 0, null) : FromRows(server, read.Value);
        }

        /// <summary>Pure: the newest row, and "over N of 24 hours": this computer's CPU over SQL Server's, summed over the
        /// measured rows (partial ones included).</summary>
        internal static OwnImpactServerView FromRows(string server, IReadOnlyList<OwnImpactHourRow> rows)
        {
            var newest = rows.OrderBy(r => r.HourUtc).LastOrDefault();
            long own = 0, sql = 0;
            var hours = 0;
            foreach (var r in rows)
            {
                if (!OwnImpactMath.IsMeasured(r.Status) || r.ComputerCpuMs is not { } c) continue;
                if (OwnImpactMath.ServerCpuMs(r) is not { } d || d <= 0) continue;
                own += c;
                sql += d;
                hours++;
            }
            return new OwnImpactServerView(server, false, newest, hours, hours > 0 ? 100.0 * own / sql : null);
        }

        /// <summary>The ceiling keys through the governor's own readers, N of M from the enabled alerts, and the community
        /// switch (fail closed in a community build without definitions).</summary>
        internal static OwnImpactSettings Settings(IConfiguration? configuration, AlertDefinitionService? definitions)
        {
            (int Slowable, int Enabled) count;
            try { count = OwnImpactGovernor.CountSlowable(definitions?.GetEnabledAlerts() ?? new List<AlertDefinition>()); }
            catch (Exception) { count = (0, 0); }
            var switchOn = definitions is null
                ? !BuildModules.Community
                : AlertEngineGate.CommunitySwitchAllows(BuildModules.Community, definitions.GetGlobalDefaults());
            return new OwnImpactSettings(
                OwnImpactGovernor.ConfiguredCeilingPercent(configuration),
                OwnImpactGovernor.ConfiguredMinMachinePercent(configuration),
                OwnImpactGovernor.ConfiguredSlowAtCeiling(configuration),
                count.Slowable, count.Enabled, switchOn);
        }

        /// <summary>Every enabled server once, trimmed, the first record winning (the collector's rule, GR-4).</summary>
        internal static List<string> EnabledServers(ServerConnectionManager? connections)
        {
            var servers = new List<string>();
            if (connections is null) return servers;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var conn in connections.GetEnabledConnections())
                foreach (var server in conn.GetServerList())
                {
                    var key = server?.Trim();
                    if (!string.IsNullOrEmpty(key) && seen.Add(key)) servers.Add(server!);
                }
            return servers;
        }

        /// <summary>The card of this running host: one entry per enabled server. Reads only.</summary>
        internal static IReadOnlyList<OwnImpactCardEntry> ForHost(IServiceProvider services, DateTime nowUtc)
        {
            var settings = Settings(services.GetService<IConfiguration>(), services.GetService<AlertDefinitionService>());
            var store = services.GetService<HistoricalPerformanceService>();
            var entries = new List<OwnImpactCardEntry>();
            foreach (var server in EnabledServers(services.GetService<ServerConnectionManager>()))
                entries.Add(Card(Read(store, server, nowUtc), settings, nowUtc));
            return entries;
        }

        // ── The card (C2-15's text) ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>True when the newest stored row's state_after is flagged or slowed (C2-04).</summary>
        internal static bool IsOver(OwnImpactServerView v) =>
            v.Newest is { } n && (n.StateAfter == OwnImpactMath.StateSlowed || n.StateAfter == OwnImpactMath.StateFlagged);

        /// <summary>FR-5 (row S17m): a newest stored row whose hour ended MORE than this long ago is old news.</summary>
        internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(2);

        /// <summary>FR-5 (row S17m): the newest stored row's hour ended more than <see cref="StaleAfter"/> before
        /// <paramref name="nowUtc"/>. Such a row states its age and is never shown as red or as over the ceiling now.
        /// Tests: OwnImpactViewTests.S17m_*.</summary>
        internal static bool IsStale(OwnImpactServerView v, DateTime nowUtc) =>
            v.Newest is { } n && nowUtc - n.HourUtc.AddHours(1) > StaleAfter;

        internal static OwnImpactCardEntry Card(OwnImpactServerView v, OwnImpactSettings s, DateTime nowUtc) =>
            new(v.Server, Lines(v, s, nowUtc), IsOver(v) && !IsStale(v, nowUtc));

        /// <summary>The card's lines for one server (C2-15, SB-11, R8, RB1-1).</summary>
        internal static IReadOnlyList<string> Lines(OwnImpactServerView v, OwnImpactSettings s, DateTime nowUtc)
        {
            if (v.CouldNotRead) return new[] { $"{v.Server}: {CouldNotReadText}." };
            if (v.Newest is not { } row)
            {
                if (!s.SwitchOn)
                    return new[] { $"{v.Server}: {OwnImpactMath.NotMeasured(AlertEngineGate.SwitchLabel + " is off")}." };
                var next = OwnImpactMath.HourStart(nowUtc).AddHours(1);
                return new[] { $"{v.Server}: no finished hour is stored for the last 24 hours yet; the next hour closes at {next.ToString("HH", Inv)}:00 UTC." };
            }

            var lines = new List<string>();
            var stale = IsStale(v, nowUtc);
            var hourEnd = row.HourUtc.AddHours(1);
            var when = $"in the hour to {hourEnd.ToString("HH", Inv)}:00 UTC"
                       + (stale ? $", {((int)Math.Floor((nowUtc - hourEnd).TotalHours)).ToString(Inv)} hours ago" : "");
            var day = v.DaySharePercent is { } ds ? $"; {AtLeast}{Pct(ds)} over {v.DayHours} of 24 hours" : "";
            if (!OwnImpactMath.IsMeasured(row.Status))
            {
                lines.Add($"{v.Server}: {row.Status} {when}{day}.");
            }
            else
            {
                var machine = OwnImpactMath.MachinePercent(row.ComputerCpuMs, row.ServerCpuCount, row.CoveredSeconds);
                var machineText = machine is { } m ? $" and {Pct(m, "0.00")} of the machine" : " (machine size unknown)";
                lines.Add($"{v.Server}: {AtLeast}{Pct(OwnImpactMath.SharePercent(row))} of SQL Server's CPU{machineText} {when} "
                          + $"({Seconds(row.ComputerCpuMs, "0.0")} of {Seconds(OwnImpactMath.ServerCpuMs(row), "N0")}; "
                          + $"a floor, the true share can be higher){day}.");
                if (row.Partial)
                    lines.Add($"Part hour: {row.CoveredSeconds / 60} of 60 minutes measured.");
                lines.Add($"Of SQL Server's CPU, the measuring process used {AtLeast}{Pct(OwnImpactMath.SharePercent(row.ProcessCpuMs, row))} "
                          + $"and every SQLTriage install together {AtLeast}{Pct(OwnImpactMath.SharePercent(row.AllCpuMs, row))}.");
                lines.Add($"Reads {AtLeast}{Count(row.ComputerLogicalReads)}, up to {row.ComputerMaxSessions ?? 0} connections (1 is the "
                          + $"measurement's). Of which the measurement: {Seconds(row.MethodCpuMs, "0.0")}.");
                lines.AddRange(TopStatements(row.Top3Json));
            }
            lines.Add(MeasuredBy(row.MeasuredBy));
            if (stale && IsOver(v))
                lines.Add($"Was over the {s.CeilingPercent}% ceiling in that hour; no newer hour is stored.");   // S17m: never present tense
            else if (row.StateAfter == OwnImpactMath.StateSlowed)
                lines.Add($"Over the {s.CeilingPercent}% ceiling: {s.Slowable} of {s.Enabled} checks and the deadlock read at half rate.");
            else if (row.StateAfter == OwnImpactMath.StateFlagged)
                lines.Add($"Over the {s.CeilingPercent}% ceiling: warning only.");
            return lines;
        }

        /// <summary>R8: the top three (text cut to 120, CPU, runs), or the plan-cache line when the list is empty.</summary>
        private static IEnumerable<string> TopStatements(string? top3Json)
        {
            if (top3Json is null) yield break;
            List<OwnImpactTopStatement> top;
            try { top = OwnImpactMath.ParseTop3(top3Json); }
            catch (System.Text.Json.JsonException) { yield break; }
            if (top.Count == 0) { yield return NoStatementsLine; yield break; }
            yield return PlanCacheLabel;
            foreach (var t in top.Take(3))
            {
                var text = t.Text ?? t.Hash ?? "(no text)";
                if (text.Length > OwnImpactMath.Top3TextMax) text = text.Substring(0, OwnImpactMath.Top3TextMax);
                yield return $"{text} (CPU {AtLeast}{(t.CpuMs / 1000.0).ToString("0.0", Inv)} s, {t.Execs.ToString("N0", Inv)} runs)";
            }
        }

        private static string MeasuredBy(string measuredBy) =>
            measuredBy.StartsWith("service", StringComparison.Ordinal) ? "Measured by the service."
            : measuredBy.StartsWith("desktop", StringComparison.Ordinal) ? "Measured by the desktop app."
            : "Measured by " + measuredBy + ".";

        private static string Pct(double? v, string format = "0.0") =>
            v is { } x ? x.ToString(format, Inv) + "%" : "an unknown share";

        private static string Seconds(long? ms, string format) =>
            ms is { } x ? (x / 1000.0).ToString(format, Inv) + " s" : "an unknown time";

        private static string Count(long? n) => n switch
        {
            null => "an unknown number",
            >= 1_000_000 => (n.Value / 1_000_000.0).ToString("0.0", Inv) + " M",
            >= 1_000 => (n.Value / 1_000.0).ToString("0.0", Inv) + " k",
            _ => n.Value.ToString(Inv),
        };
    }
}
