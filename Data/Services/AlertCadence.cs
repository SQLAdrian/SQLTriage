/* In the name of God, the Merciful, the Compassionate */

using System.Globalization;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    ///
    /// <para><b>THE INVARIANTS.</b> (I1) Every shipped alert names exactly one tier from <see cref="TierPeriodSeconds"/>,
    /// and nothing else in the product states a tier period. (I2) Its shipped <c>frequencySeconds</c> equals that period,
    /// and it carries no <c>cooldownMinutes</c>, unless its id is in <see cref="FrequencyAllowList"/> with a reason.
    /// (I3) An open episode notifies when it opens, then once every <see cref="ReminderMinutes"/> while it stays open.
    /// (I5) Opened, reminder and resolved notifications are told apart by <see cref="AlertNotification.Kind"/>, and the
    /// words that say which is which live HERE (<see cref="LabelForDispatch"/>), applied once before any channel sends.</para>
    ///
    /// <para><b>R1: the engine still reads <c>frequencySeconds</c>.</b> The tier is the DECLARED source; the census keeps
    /// the shipped value equal to it, and an operator's edit of <c>frequencySeconds</c> keeps working. There is no second
    /// runtime path that derives a frequency from the tier.</para>
    ///
    /// <para>Guards, by real name: AlertCadenceTierCensusTests (the shipped file against this table),
    /// AlertCadenceMigratorTests (existing installs), AlertReminderCadenceTests (the reminder and resolved cadence).</para>
    /// </summary>
    public static class AlertCadence
    {
        public const string Urgent = "urgent";
        public const string Performance = "performance";
        public const string Hourly = "hourly";
        public const string Hygiene = "hygiene";

        /// <summary>The tier periods. THE ONLY place a tier period is stated.</summary>
        public static readonly IReadOnlyDictionary<string, int> TierPeriodSeconds =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [Urgent] = 60,
                [Performance] = 900,
                [Hourly] = 3600,
                [Hygiene] = 21600,
            };

        /// <summary>The period of <paramref name="tier"/>, or false for a blank or unknown tier (an operator-created
        /// alert carries none).</summary>
        public static bool TryGetPeriod(string? tier, out int seconds)
        {
            seconds = 0;
            return !string.IsNullOrWhiteSpace(tier) && TierPeriodSeconds.TryGetValue(tier.Trim(), out seconds);
        }

        /// <summary>The tier as the Alerts page shows it, read-only: "Hourly", or empty for an alert with no tier.</summary>
        public static string DisplayName(string? tier)
            => TryGetPeriod(tier, out _) ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(tier!.Trim().ToLowerInvariant()) : string.Empty;

        /// <summary>
        /// I3: the reminder period of an open episode, in minutes (6 h). Shipped as <c>globalDefaults.cooldownMinutes</c>
        /// and the model default of <see cref="AlertGlobalDefaults.CooldownMinutes"/>; the census holds the shipped value
        /// to this constant. The engine keeps reading the cooldown (R4), so an operator's own value still wins.
        /// </summary>
        public const int ReminderMinutes = 360;

        /// <summary>
        /// A7 (orchestrator default, 2026-10-15, put to Adrian): an ACKNOWLEDGED episode gets no reminders; its resolved
        /// note still goes. Before this lane acknowledging stopped nothing (NotifyFiringCycle had no status check).
        /// Adrian's other answer, "keep reminding", is this one constant set to false.
        /// </summary>
        public const bool AcknowledgeStopsReminders = true;

        /// <summary>
        /// alert's look-back window is. Evaluations of one alert are one period apart, or one period plus one 30 s tick
        /// (AlertEvaluationService's due clock, AlertEvaluation:BaseTickSeconds), so a window of exactly the period would
        /// drop the events of a late tick. Two default ticks. An event inside the overlap can be counted by two checks in a
        /// row; that keeps an open episode open one more period and sends nothing extra (event alerts fire per COUNT, and
        /// an open episode does not re-notify before its reminder).
        /// </summary>
        public const int LookbackToleranceSeconds = 60;

        /// <summary>
        /// THE ONE LOOK-BACK FUNCTION (lane bundle-alert-windows, 2026-10-26). INVARIANT: every event alert's window is
        /// <c>LookbackSeconds(period)</c>, the period it is checked at plus <see cref="LookbackToleranceSeconds"/>, so an
        /// event that happened since the previous check is counted and none falls between two checks. The C# readers
        /// (AlertEvaluationService.EventWindowSeconds: the three error-log scans and the deadlock counter window) call it
        /// with the alert's EFFECTIVE frequency; the five JSON bodies carry its value as a literal
        /// <c>DATEADD(SECOND, -n, GETDATE())</c> for their shipped frequency. Guard, by real name:
        /// EventWindowLookbackCensusTests (reads the syntax tree of every reader, from <see cref="EventWindowAlerts"/>).
        /// </summary>
        public static int LookbackSeconds(int periodSeconds) => periodSeconds + LookbackToleranceSeconds;

        /// <summary>Which code reads an event alert's window (lane bundle-alert-windows).</summary>
        public enum EventWindowReader
        {
            /// <summary>The alert's own JSON query, a literal <c>DATEADD(SECOND, -n, GETDATE())</c>.</summary>
            ShippedQuery,
            /// <summary>AlertEvaluationService.BuildErrorLogScanSql (queryMode error_log_scan); the JSON query never runs.</summary>
            ErrorLogScan,
            /// <summary>DeadlockCounterWindow (queryMode deadlock_count); the JSON query never runs.</summary>
            DeadlockCounter,
        }

        /// <summary>
        /// inside a look-back window of <see cref="LookbackSeconds"/>, so an episode is one burst of events and "it
        /// cleared" only means the window moved on. Until 2026-10-26 this set was DERIVED from the frequency allow-list
        /// (the 5-minute entries); the windows now follow the period, the 9 left the allow-list, and the set is declared
        /// here so that leaving it switches on nothing (resolved notes stay off). Guards, by real name:
        /// AlertCadenceTierCensusTests.Every_allow_list_entry_names_a_shipped_id_and_a_reason (exactly these 9) and
        /// EventWindowLookbackCensusTests (every reader's window, from this table; fails on an empty table).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, EventWindowReader> EventWindowAlerts =
            new Dictionary<string, EventWindowReader>(StringComparer.OrdinalIgnoreCase)
            {
                ["error_log_fatal"] = EventWindowReader.ErrorLogScan,
                ["logon_failure"] = EventWindowReader.ErrorLogScan,
                ["error_log_severity"] = EventWindowReader.ErrorLogScan,
                ["data_file_autogrow"] = EventWindowReader.ShippedQuery,
                ["log_file_autogrow"] = EventWindowReader.ShippedQuery,
                ["tempdb_autogrow"] = EventWindowReader.ShippedQuery,
                ["agent_job_failure"] = EventWindowReader.ShippedQuery,
                ["agent_job_completion"] = EventWindowReader.ShippedQuery,
                ["deadlock"] = EventWindowReader.DeadlockCounter,
            };

        /// <summary>One I2 exception: the shipped frequency an alert keeps instead of its tier period, and why.</summary>
        public sealed record FrequencyException(int Seconds, string Reason);

        /// <summary>
        /// THE ONE I2 ALLOW-LIST (A1). These alerts keep a shipped frequency other than their tier period. The census
        /// (AlertCadenceTierCensusTests) proves every entry names a shipped id and has a reason. The nine event-window
        /// alerts left it on 2026-10-26 (lane bundle-alert-windows): their windows now follow their period
        /// (<see cref="LookbackSeconds"/>), so they run at their tier.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, FrequencyException> FrequencyAllowList =
            new Dictionary<string, FrequencyException>(StringComparer.OrdinalIgnoreCase)
            {
                ["index_fragmentation"] = new(86400, "a sys.dm_db_index_physical_stats scan; once a day is enough"),
                ["deadlock_rate"] = new(60, "per-minute rate of a cumulative counter; a longer period dilutes it"),
                // Lane collector-cadence-and-report (CC6): measured 2026-11-17 on `.` at 250 ms CPU and 64,769 reads a run.
                ["low_compression_success_rates"] = new(86400, "a 64,769-read scan; once a day is enough (Adrian 2026-11-17)"),
            };

        /// <summary>
        /// A9: the EVENT alerts. Each counts events inside a fixed window, so an episode is one burst of events and "it
        /// cleared" only means the window moved on: they send NO resolved note. Exactly the ids of
        /// <see cref="EventWindowAlerts"/> (re-sourced from that declaration on 2026-10-26; it was derived from the
        /// allow-list). deadlock_rate is a rate condition, not an event window, and does send one.
        /// </summary>
        public static readonly IReadOnlySet<string> EventAlertIds =
            EventWindowAlerts.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when an episode of this alert sends a resolved note when it closes (A9).</summary>
        public static bool SendsResolvedNote(string alertId) => !EventAlertIds.Contains(alertId);

        /// <summary>
        /// A4: whether the baseline seeder (which runs every 15 s while seeding) may run this alert. Keyed on COST, not on
        /// the tier: an allow-listed alert shipped slower than hourly (index_fragmentation, a ~120k-read scan; PROVED on AG2
        /// 2026-10-13, AlertBaselineService.SeedHorizonSeconds) is never seedable. A tiered catalogue alert otherwise is:
        /// the tiers made most of them slower without making their queries dearer. An alert with no tier (an operator's
        /// own) keeps the 2026-10-13 horizon on its own frequency. Guard:
        /// BaselineSeederTerminationTests.Every_shipped_seedable_alert_runs_inside_the_seed_horizon.
        /// </summary>
        public static bool SeedableByCost(AlertDefinition alert, int seedHorizonSeconds)
        {
            if (FrequencyAllowList.TryGetValue(alert.Id, out var exception) && exception.Seconds > TierPeriodSeconds[Hourly]) return false;
            return TryGetPeriod(alert.CadenceTier, out _) || alert.FrequencySeconds <= seedHorizonSeconds;
        }

        // ── R11 / A12 wording: the client-visible strings, ONE place, so a wording change is one edit ──────────────

        /// <summary>The subject prefix of a reminder. It is put in front of the alert name every channel shows.</summary>
        public const string ReminderSubjectPrefix = "[REMINDER] ";

        /// <summary>The subject prefix of a resolved note.</summary>
        public const string ResolvedSubjectPrefix = "[RESOLVED] ";

        /// <summary>The reminder's message prefix: {0} the opening instant in this server's local time, {1} how long it
        /// has been open, {2} the reminder period.</summary>
        public const string ReminderMessageFormat = "Still open since {0} ({1}). Next reminder in {2} unless it clears. ";

        /// <summary>The resolved note's message prefix: {0} how long the episode was open. The alert's own message follows.</summary>
        public const string ResolvedMessageFormat = "Cleared after {0}. ";

        /// <summary>A span as a person says it: "6 h", "45 min", "2 h 5 min", "1 d 3 h", "under 1 min".</summary>
        public static string FormatDuration(TimeSpan span)
        {
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            var minutes = (long)Math.Round(span.TotalMinutes, MidpointRounding.AwayFromZero);
            if (minutes < 1) return "under 1 min";
            var d = minutes / 1440; var h = (minutes % 1440) / 60; var m = minutes % 60;
            var parts = new List<string>();
            if (d > 0) parts.Add(d.ToString(CultureInfo.InvariantCulture) + " d");
            if (h > 0) parts.Add(h.ToString(CultureInfo.InvariantCulture) + " h");
            if (m > 0 && d == 0) parts.Add(m.ToString(CultureInfo.InvariantCulture) + " min");
            return string.Join(" ", parts);
        }

        /// <summary>
        /// THE ONE LABEL FUNCTION (I5, A8). Called by <c>NotificationChannelService.DispatchAsync</c> before any channel
        /// sends, so every sender (and every operator-edited template, which renders <c>alert_name</c> and
        /// <c>message</c>) carries the label without a token of its own. <see cref="AlertNotificationKind.Opened"/> returns
        /// the SAME instance, unchanged: an opened alert and a scheduled-task email are byte-identical to before.
        /// </summary>
        public static AlertNotification LabelForDispatch(AlertNotification n)
        {
            if (n.Kind == AlertNotificationKind.Opened) return n;
            var opened = n.EpisodeOpenedAtUtc ?? n.TriggeredAt;
            var open = n.TriggeredAt - opened;
            string prefix, message;
            if (n.Kind == AlertNotificationKind.Reminder)
            {
                prefix = ReminderSubjectPrefix;
                message = string.Format(CultureInfo.InvariantCulture, ReminderMessageFormat,
                    DateTime.SpecifyKind(opened, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    FormatDuration(open), FormatDuration(n.ReminderEvery ?? TimeSpan.FromMinutes(ReminderMinutes)));
            }
            else
            {
                prefix = ResolvedSubjectPrefix;
                message = string.Format(CultureInfo.InvariantCulture, ResolvedMessageFormat, FormatDuration(open));
            }
            return new AlertNotification
            {
                Id = n.Id, AlertName = prefix + n.AlertName, Metric = n.Metric, CurrentValue = n.CurrentValue,
                ThresholdValue = n.ThresholdValue, BasisKind = n.BasisKind, HitCount = n.HitCount, Severity = n.Severity,
                Message = message + n.Message, TriggeredAt = n.TriggeredAt, IsAcknowledged = n.IsAcknowledged,
                InstanceName = n.InstanceName, SendEmail = n.SendEmail, Kind = n.Kind,
                EpisodeOpenedAtUtc = n.EpisodeOpenedAtUtc, ReminderEvery = n.ReminderEvery, TaskRun = n.TaskRun,
                IncidentKey = n.IncidentKey,
                // Every settable property but AlertName and Message is copied unchanged; a property added to AlertNotification
                // and not copied here goes red in IncidentChannelLifecycleTests.LabelForDispatch_copiesEveryPropertyButTheTwoItRewords.
            };
        }

        /// <summary>
        /// A8, rewritten by lane bundle-alert-channels-and-sealed-secrets (A4): which channels take a notification of this
        /// kind. EVERY channel takes every kind. The incident channels hold ONE incident per alert episode: PagerDuty
        /// re-triggers the opening's dedup key (folded into the open incident) and sends <c>resolve</c> on the resolved
        /// note; ServiceNow finds the episode's incident by its correlation ID and updates or resolves it, and never opens
        /// a second one for a reminder or a resolved note. The Opened-only exemption that stood here is deleted. Kept as
        /// the one seam the dispatcher's routing judgement consults. Guard: IncidentChannelLifecycleTests.
        /// </summary>
        public static bool ChannelTakes(string channelName, AlertNotificationKind kind) => true;
    }
}
