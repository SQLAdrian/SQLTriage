/* In the name of God, the Merciful, the Compassionate */

using System.Text.Json.Serialization;

namespace SQLTriage.Data.Models
{
    public class AlertThreshold
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = Guid.NewGuid().ToString();

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("metric")]
        public string Metric { get; set; } = string.Empty; // e.g., "cpu", "memory", "connections", "deadlocks"

        [JsonPropertyName("condition")]
        public string Condition { get; set; } = "greater_than"; // greater_than, less_than, equals

        [JsonPropertyName("thresholdValue")]
        public double ThresholdValue { get; set; }

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("severity")]
        public string Severity { get; set; } = "warning"; // info, warning, critical

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;
    }

    public class AlertNotification
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string AlertName { get; set; } = string.Empty;
        public string Metric { get; set; } = string.Empty;

        /// <summary>
        /// The metric reading that fired this alert, or NULL when nothing was measured.
        ///
        /// <para>N-2, 2026-08-22. This was a plain double, so every channel's connectivity
        /// test-send -- which measures nothing at all -- shipped "Current Value: 0.00" to whoever
        /// clicked Test. Two of the seven test paths even assigned <c>CurrentValue = 0</c>
        /// explicitly, one line above the C3 comment explaining why ThresholdValue must stay null
        /// in exactly that situation. Same class, same fix: nullable, and a phrase where the
        /// number would go.</para>
        ///
        /// <para>Render <see cref="CurrentValueText"/>, never this, on any human-facing surface.
        /// JSON payloads serialize the raw property and therefore emit <c>null</c>, which is the
        /// honest wire value for a reading that was never taken.</para>
        /// </summary>
        public double? CurrentValue { get; set; }

        /// <summary>
        /// What a channel prints where a metric reading would go. One place makes the decision,
        /// so eleven render sites across seven channels cannot disagree about the same send.
        ///
        /// <para>The phrase names NO cause. It said "not measured (connectivity test)" for half a
        /// day, and that sentence is false on a sender that is not a connectivity test:
        /// <c>ScheduledTaskEngine</c> builds an AlertNotification for a completed scheduled task
        /// and never sets a reading, so a Teams card or a ServiceNow incident for a finished task
        /// would have explained itself as a connectivity test. "not measured" is the word this
        /// product already uses for an absent reading everywhere else
        /// (<c>IndexAnalysisRendering.Unmeasured</c>), and it is true for every sender.</para>
        /// </summary>
        public string CurrentValueText => CurrentValue.HasValue
            ? CurrentValue.Value.ToString("N2")
            : "not measured";

        /// <summary>
        /// The threshold that was actually crossed, or NULL when the condition that fired did not
        /// involve one (gate fix C3, 2026-08-05). Four conditions can fire an alert and only two
        /// carry a threshold; the evaluation service used to coerce the other two to 0, so a trend
        /// fire reached every notification channel rendering "threshold: 0.00", a number that
        /// exists in no alert definition, in the message a DBA is paged with.
        /// Render <see cref="ThresholdText"/>, never this, on any human-facing surface.
        /// </summary>
        public double? ThresholdValue { get; set; }

        /// <summary>
        /// Which condition fired, as the name of an <c>AlertBasisKind</c> member (a string here to
        /// keep this model free of a dependency on the service layer). Empty when unrecorded.
        /// </summary>
        public string BasisKind { get; set; } = string.Empty;

        /// <summary>
        /// What a channel prints where a threshold would go. THE one place that decision is made,
        /// so six default templates and a dozen hard-coded channel payloads cannot disagree about
        /// the same fire. Never returns a number the basis did not measure.
        /// </summary>
        /// <remarks>INV-B6 twin (L1): the basis is read FIRST, so a learned fire says its number was
        /// learned and a trend fire says what it forecast. Pinned by
        /// AlertTemplateThresholdConditioningTests.The_threshold_text_is_decided_in_exactly_one_place.</remarks>
        public string ThresholdText => BasisKind switch
        {
            "LearnedBaseline" when ThresholdValue.HasValue =>
                $"{ThresholdValue.Value:N2} (learned from recent history; bounded by the product floor)",
            "TrendAnomaly" =>
                "not applicable (a trend forecast: at the current rate the fixed warning is crossed within 24 h)",
            "BaselineDeviation" =>
                "not applicable (fired on deviation from this alert's baseline average, not a threshold)",
            _ when ThresholdValue.HasValue => ThresholdValue.Value.ToString("N2"),
            _ => "not recorded",
        };

        /// <summary>
        /// How many consecutive evaluations this alert has been firing for, or NULL when the
        /// sender never counted (a connectivity test-send, or the legacy AlertingService path).
        ///
        /// <para>N-1, 2026-08-22. This field did not exist, and AlertTemplateService rendered the
        /// {{hit_count}} token as the literal string "1" for every notification it rendered. The
        /// real count lives on <see cref="AlertState.HitCount"/>, is incremented on every re-fire,
        /// and was simply never carried to the notification -- so a client reading the ALERT EMAIL
        /// for an alert that had been re-firing for six hours was told it had fired once. Same
        /// shape as the C3 threshold fix below: plumb the measured value, and print a phrase
        /// rather than a number when nobody measured.</para>
        ///
        /// <para>SCOPE, measured on the wire and not asserted (2026-08-23,
        /// ChannelPayloadReachCensusTests): the EMAIL is the only surface a hit count ever reached.
        /// AlertTemplateService.Render is called on the Email template alone; the Teams, Slack,
        /// webhook, PagerDuty, ServiceNow and WhatsApp payloads are hard-coded objects with no
        /// hit-count field, so they never printed the fabricated one and they still print no
        /// count. The Slack, webhook and ServiceNow ChannelTemplates DO carry the token and the
        /// Alerts page advertises it, but nothing renders those templates.</para>
        /// </summary>
        public int? HitCount { get; set; }

        /// <summary>
        /// What a channel prints where a hit count would go. Mirrors <see cref="ThresholdText"/>:
        /// one place makes the decision, and it never returns a number nobody counted.
        /// </summary>
        public string HitCountText => HitCount.HasValue
            ? HitCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "not recorded";

        public string Severity { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;

        /// <summary>
        /// UTC. Every writer that sets this explicitly already uses <see cref="DateTime.UtcNow"/>
        /// (AlertEvaluationService's two dispatch paths), and every reader labels or names it as
        /// UTC without converting -- six default channel templates say "Time (UTC)" or emit a
        /// literal "triggered_at_utc"/"triggeredAtUtc" JSON key, and the Slack/Teams footer builds
        /// its epoch timestamp via <c>new DateTimeOffset(TriggeredAt, TimeSpan.Zero)</c>, which is
        /// only correct if the value already IS UTC. The old default of <c>DateTime.Now</c> was the
        /// one path that broke that contract: a caller that left this field unset (the legacy
        /// AlertingService.cs threshold path) shipped local time labelled UTC everywhere it landed.
        /// </summary>
        public DateTime TriggeredAt { get; set; } = DateTime.UtcNow;
        public bool IsAcknowledged { get; set; }

        /// <summary>
        /// The instance this notification was triggered for (empty = global).
        /// </summary>
        public string InstanceName { get; set; } = string.Empty;

        /// <summary>
        /// When false, email is suppressed for this notification (per alert definition).
        ///
        /// <para><b>Escalations (corrected 2026-09-11, amended by lane service-first-U3).</b> An escalation sets
        /// this only when the global route <c>emailNotifyingAlerts</c> is on (AlertRouting.EscalationEmailWanted);
        /// with the route undecided or off it stays false and the blank route never reaches SMTP. Pinned by
        /// <c>SpecialAlertEscalationTests.EscalationNotification_isCriticalAndNeverEmail_soAlertConfigurationLine157IsWrong</c>
        /// (route null) and EmailRouteTests (route on).</para>
        /// </summary>
        public bool SendEmail { get; set; } = false;

        /// <summary>
        /// I5 (lane alert-cadence-tiers, 2026-10-15): what this notification IS - the opening of an episode, a reminder
        /// that it is still open, or the note that it cleared. Set in ONE place,
        /// <c>AlertEvaluationService.BuildEpisodeNotification</c>; every other sender (escalation, engine health, a
        /// scheduled task, a channel test) leaves the default, <see cref="AlertNotificationKind.Opened"/>, which adds no
        /// label. The words are added once, by <see cref="SQLTriage.Data.Services.AlertCadence.LabelForDispatch"/>, before
        /// any channel sends. Guard: AlertReminderCadenceTests.
        /// </summary>
        public AlertNotificationKind Kind { get; set; } = AlertNotificationKind.Opened;

        /// <summary>UTC. When the alert episode this note belongs to opened: set on every episode note (the opening, a
        /// reminder, the resolved note) and on an escalation, from <c>AlertState.FirstTriggered</c>, which the history row
        /// carries across a restart. Null on a note with no episode (a scheduled task, an engine notice, a channel test).
        /// ServiceNow names the episode's incident with it (lane bundle-alert-channels-and-sealed-secrets A4, ruling R-H4).
        /// Guard: IncidentChannelLifecycleTests.</summary>
        public DateTime? EpisodeOpenedAtUtc { get; set; }

        /// <summary>
        /// A4 (lane bundle-alert-channels-and-sealed-secrets, ruling R-H3): the alert's own name, unlabelled, set by
        /// <c>AlertEvaluationService.BuildFiringNotification</c> and <c>BuildEscalationNotification</c> and copied by
        /// <c>AlertCadence.LabelForDispatch</c>, which prefixes <see cref="AlertName"/> with <c>[REMINDER] </c> or
        /// <c>[RESOLVED] </c>. An incident channel keys its incident on this, so the opening, its reminders, an escalation
        /// and the resolved note all reach the SAME incident. Null on a note with no alert (a task, an engine notice, a
        /// test), which keys on its <see cref="AlertName"/> as before. Guard: IncidentChannelLifecycleTests.
        /// </summary>
        public string? IncidentKey { get; set; }

        /// <summary>The reminder period in force, which a reminder states ("Next reminder in 6 h"); null otherwise.</summary>
        public TimeSpan? ReminderEvery { get; set; }

        /// <summary>
        /// A3 (lane bundle-alert-channels-and-sealed-secrets): set ONLY by
        /// <c>ScheduledTaskEngine.BuildTaskCompletionNotification</c>, and its presence is what makes this a TASK note. Every
        /// channel decides "task or alert" from this property, never from the <c>Scheduled Task:</c> name (a string match is
        /// not evidence). Null on every alert note. Copied by <c>AlertCadence.LabelForDispatch</c>. Guard: TaskEmailBodyTests.
        /// </summary>
        public TaskRun? TaskRun { get; set; }
    }

    /// <summary>
    /// A3 (lane bundle-alert-channels-and-sealed-secrets): what a COMPLETED SCHEDULED TASK's note is about, and THE ONE PLACE
    /// its words are made (Adrian's layout W2, widget 2026-11-13, "Own task layout"): the email subject, and the six facts
    /// every task surface prints in this order, with no severity, metric, reading, threshold or hit count. The email body,
    /// the Teams and Slack cards and the PagerDuty, ServiceNow and WhatsApp texts all read <see cref="Facts"/>.
    /// Guard: TaskEmailBodyTests.
    /// </summary>
    public sealed record TaskRun(string TaskName, string? Server, int RowCount, double ElapsedSeconds, DateTime CompletedAtUtc)
    {
        /// <summary>What the Server fact says when the run recorded no server (W2).</summary>
        public const string NoServerText = "not recorded";

        /// <summary><c>Scheduled task: {task} completed on {server}</c>, or <c>Scheduled task: {task} completed</c> with no server.</summary>
        public string Subject => string.IsNullOrWhiteSpace(Server)
            ? $"Scheduled task: {TaskName} completed"
            : $"Scheduled task: {TaskName} completed on {Server}";

        /// <summary>The six facts, in W2's order: Task, Server, Rows returned, Duration, Completed (UTC), Machine. Plain
        /// text: each surface encodes them for its own format.</summary>
        public IReadOnlyList<(string Label, string Value)> Facts() => new[]
        {
            ("Task", TaskName),
            ("Server", string.IsNullOrWhiteSpace(Server) ? NoServerText : Server!),
            ("Rows returned", RowCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("Duration", ElapsedSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " s"),
            ("Completed (UTC)", CompletedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)),
            ("Machine", Environment.MachineName),
        };

        /// <summary>The facts as "Label: Value" lines, for the plain-text surfaces (ServiceNow, WhatsApp).</summary>
        public string FactLines() => string.Join("\n", Facts().Select(f => $"{f.Label}: {f.Value}"));
    }

    /// <summary>I5: the three things a notification about an alert episode can be. Opened is the default and adds no label.</summary>
    public enum AlertNotificationKind
    {
        Opened = 0,
        Reminder = 1,
        Resolved = 2,
    }

    // ── Alert Definitions File (JSON root) ──────────────────────────────

    public class AlertDefinitionsFile
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0";

        [JsonPropertyName("globalDefaults")]
        public AlertGlobalDefaults GlobalDefaults { get; set; } = new();

        [JsonPropertyName("categories")]
        public List<AlertCategory> Categories { get; set; } = new();

        [JsonPropertyName("alerts")]
        public List<AlertDefinition> Alerts { get; set; } = new();
    }

    public class AlertGlobalDefaults
    {
        /// <summary>The reminder period of an open episode (I3, lane alert-cadence-tiers): the default is
        /// <see cref="SQLTriage.Data.Services.AlertCadence.ReminderMinutes"/>, 6 h. Before 2026-10-15 it was 5 minutes,
        /// and an open episode re-notified every 5 minutes.</summary>
        [JsonPropertyName("cooldownMinutes")]
        public int CooldownMinutes { get; set; } = SQLTriage.Data.Services.AlertCadence.ReminderMinutes;

        [JsonPropertyName("autoAcknowledgeHours")]
        public int AutoAcknowledgeHours { get; set; } = 24;

        [JsonPropertyName("retentionDays")]
        public int RetentionDays { get; set; } = 365;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>null = undecided (existing install, banner pending) = off. Shipped true.</summary>
        [JsonPropertyName("quietCauseAlerts")]
        public bool? QuietCauseAlerts { get; set; }

        /// <summary>null = undecided = off. When true, every notification that is sent also goes to email. Shipped true.</summary>
        [JsonPropertyName("emailNotifyingAlerts")]
        public bool? EmailNotifyingAlerts { get; set; }

        /// <summary>Community builds only (INV-N1). null or false = alert checks off. Never shipped; ignored by full builds.</summary>
        [JsonPropertyName("communityAlertChecks")]
        public bool? CommunityAlertChecks { get; set; }
    }

    public class AlertCategory
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("icon")]
        public string Icon { get; set; } = string.Empty;
    }

    public class AlertDefinition
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("severity")]
        public string Severity { get; set; } = "Medium";

        [JsonPropertyName("thresholds")]
        public AlertThresholds Thresholds { get; set; } = new();

        [JsonPropertyName("unit")]
        public string Unit { get; set; } = string.Empty;

        [JsonPropertyName("operator")]
        public string Operator { get; set; } = "greater_than";

        /// <summary>
        /// ⚠ NOT READ BY ANYTHING. Kept only so an existing <c>alert-definitions.json</c> round-trips
        /// its <c>durationSeconds</c> value instead of losing it on the next save.
        ///
        /// <para><b>2026-08-28, strings lane fix round.</b> The alert editor carried a "Sustain
        /// duration (sec)" spinner bound to this property under the caption "Must stay over threshold
        /// for this long before firing. 0 = immediate." Nothing consulted it: a whole-tree census of
        /// <c>DurationSeconds</c> across every .cs and .razor found this declaration, that one editor
        /// binding, two test fixtures and a set of unrelated types. An operator who set it to 60 to
        /// damp a flapping alert got a persisted number and an alert that still fired on the next
        /// breach. The control is gone; this property is not, because deleting it would silently drop
        /// the value out of every installed config file the first time an operator pressed Save.</para>
        ///
        /// <para>IF SOMEONE IMPLEMENTS IT, read this first. Two shipped alerts carry
        /// <c>durationSeconds: 30</c> - <c>instance_unreachable</c> and <c>machine_unreachable</c>,
        /// both Critical - so honouring this value would DELAY the two alerts that say a server is
        /// down by thirty seconds, on every install, as a side effect of making a control real.
        /// Decide that deliberately and say so in the descriptions, or ship the feature with those
        /// two at 0. The operator's damping need is already served by Cooldown / Next Alert Delay,
        /// which is read.</para>
        ///
        /// <para><b>2026-09-18, change Q14 fix round 2.</b> A hold that IS read now exists, and it is
        /// <see cref="HoldSeconds"/>, not this property. It was given its own name on purpose: eleven
        /// shipped alerts carry a non-zero value here (the two unreachable alerts at 30 among them), so
        /// making this one real would have changed when all eleven fire on every install. The new
        /// property is absent, which means 0, on every alert except the one the owner ruled on.</para>
        /// </summary>
        [JsonPropertyName("durationSeconds")]
        public int DurationSeconds { get; set; } = 300;

        /// <summary>
        /// Seconds a breach must last before the alert fires. 0, the default and the value of every
        /// alert that does not carry the property, fires on the first breaching measurement, which is
        /// how every alert behaved before this property existed.
        ///
        /// <para><b>INVARIANT: AN ALERT WITH A HOLD FIRES ONLY WHEN EVERY MEASUREMENT OF AN UNBROKEN RUN
        /// HAS BREACHED, AND THE RUN HAS LASTED AT LEAST THIS MANY SECONDS.</b> The run starts at the
        /// first breaching measurement. The alert fires on the first breaching measurement taken at
        /// least <c>HoldSeconds</c> after that. A measured value that does not breach ENDS the run. A
        /// cycle that attempted the alert and got no value (a failed query, a NULL, a handler that
        /// could not measure) BREAKS it, so the next breach starts a new run: nothing known to be high
        /// was seen across the gap. So does a gap with no attempt at all that is longer than two due
        /// intervals plus one tick. The hold decides only whether a NEW episode opens; an alert that is
        /// already active updates on every breaching cycle as before. Enforced for the standard and
        /// the built-in-handler paths alike by
        /// <c>AlertEvaluationService.ObserveBreachForHold</c>, and proved by AlertBreachHoldTests.</para>
        ///
        /// <para><b>Why it exists (owner's ruling R2, decisions 2026-09-18 04:21).</b>
        /// <c>sql_response_time</c> is timed inside SQLTriage, so a stalled SQLTriage process reads slow
        /// too: the Q14 gate starved the app's thread pool on a healthy .\NEW2022 and one cycle read
        /// 1,418.6 ms (Warning) and, on a second build, 2,117.99 ms (Critical). That alert ships a hold
        /// of 120 seconds, so one stalled cycle cannot page. Not settable in the alert editor.</para>
        /// </summary>
        [JsonPropertyName("holdSeconds")]
        public int HoldSeconds { get; set; }

        [JsonPropertyName("frequencySeconds")]
        public int FrequencySeconds { get; set; } = 60;

        /// <summary>
        /// The alert's cadence tier (lane alert-cadence-tiers, 2026-10-15): urgent, performance, hourly or hygiene, whose
        /// periods live ONLY in <see cref="SQLTriage.Data.Services.AlertCadence.TierPeriodSeconds"/>. DECLARATIVE: the
        /// engine still schedules on <see cref="FrequencySeconds"/> (ruling R1), and AlertCadenceTierCensusTests holds the
        /// shipped frequency to the tier. A string, not a nullable enum, so a UI save keeps it and it may sit in
        /// AlertDefinitionMigrator.MergeableProperties (AlertCumulativeRateTests refuses a nullable there). Empty on an
        /// operator-created alert, which the Alerts page shows with no tier.
        /// </summary>
        [JsonPropertyName("cadenceTier")]
        public string CadenceTier { get; set; } = string.Empty;

        [JsonPropertyName("cooldownMinutes")]
        public int? CooldownMinutes { get; set; }

        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("queryMode")]
        public string? QueryMode { get; set; }

        [JsonPropertyName("remediation")]
        public string? Remediation { get; set; }

        /// <summary>
        /// When true, this alert fires even outside the operational window (e.g. connectivity checks, disk full).
        /// Still suppressed during an active maintenance window.
        /// </summary>
        [JsonPropertyName("alwaysAlert")]
        public bool AlwaysAlert { get; set; }

        // ── Routing ────────────────────────────────────────────────────

        /// <summary>Channel ID to use for this alert (overrides global default). Empty = use global.
        ///
        /// <para><b>What a pick does (wired 2026-09-25, lane alert-routing-wiring; the owner ruled
        /// ARW-D1..D4 and D8).</b> Blank (null / empty / whitespace, which all 80 shipped alerts
        /// carry) = the global route: every enabled channel that meets its minimum severity, and
        /// email only when Send email on trigger is ticked, exactly as before. A pick = that channel
        /// only, for the firing notification and, unless the alert has its own
        /// <see cref="EscalationChannel"/>, for the escalation too. If the pick cannot deliver
        /// (unknown id, channel disabled, or below that channel's minimum severity) the alert goes on
        /// the global route and a Warning says why; it is never sent less widely than a blank pick
        /// would be.
        /// Email: <see cref="SendEmail"/> still emails whatever the pick, and a pick of "smtp"
        /// emails even with <see cref="SendEmail"/> clear. The value is the picker's lowercase key
        /// ("pagerduty"), matched case-insensitively and trimmed.</para>
        ///
        /// <para>Read in exactly one place, <c>Data/Services/AlertRouting.cs</c>. Before this lane it
        /// was saved and read by nothing, so an upgraded install may carry an old pick; the engine
        /// logs each one at startup. Guards, by their real names:
        /// <c>EscalationChannelRoutingTests.TheEngineHandsTheAlertsPrimaryChannelToTheFiringDispatcher</c>,
        /// <c>EscalationChannelRoutingTests.APickThatAdmitsNothing_fallsBackToTheGlobalRouteAndSaysWhy</c>
        /// and <c>ChannelRoutingPropertyCensusTests.EveryChannelRoutingPropertyIsEitherWiredOrKnowinglyNot</c>.</para>
        /// </summary>
        [JsonPropertyName("primaryChannel")]
        public string? PrimaryChannel { get; set; }

        /// <summary>When true, send an email notification via the configured SMTP channel.</summary>
        [JsonPropertyName("sendEmail")]
        public bool SendEmail { get; set; }

        /// <summary>Operator opt-in: send this cause alert's notifications even while quiet cause alerts is on.</summary>
        [JsonPropertyName("notifyEvenIfCause")]
        public bool NotifyEvenIfCause { get; set; }

        /// <summary>
        /// Override the global cooldown for repeat notifications on this alert.
        /// How many minutes to wait before sending another notification for the same active alert.
        /// </summary>
        [JsonPropertyName("nextAlertDelayMinutes")]
        public int? NextAlertDelayMinutes { get; set; }

        // ── Escalation ─────────────────────────────────────────────────

        /// <summary>When true, escalate to critical severity + escalation channel if unacknowledged.</summary>
        [JsonPropertyName("escalate")]
        public bool Escalate { get; set; }

        /// <summary>
        /// Trigger escalation after this many events within <see cref="EscalationWindowMinutes"/>.
        /// 0 = escalate on any single event.
        /// </summary>
        [JsonPropertyName("escalationThresholdEvents")]
        public int EscalationThresholdEvents { get; set; } = 0;

        /// <summary>Rolling window (minutes) for counting escalation events. 0 = any single event.</summary>
        [JsonPropertyName("escalationWindowMinutes")]
        public int EscalationWindowMinutes { get; set; } = 0;

        /// <summary>Channel ID to notify on escalation. Empty = same as primary.
        ///
        /// <para><b>THE INVARIANT, and the reason this property is dangerous:</b> <i>empty means
        /// EVERY admitted channel, never none.</i> All 80 shipped alerts carry <c>null</c> here, so
        /// the blank case is the path every existing definition takes; reading blank as "no channel
        /// selected" would route every escalation to nowhere and log nothing. The value is the
        /// picker's lowercase key ("pagerduty", "servicenow"), matched case-insensitively against
        /// <c>NotificationChannelService.ChannelNames</c>.</para>
        ///
        /// <para><b>Wired 2026-09-11 (special-alerts-escalation-parity).</b> Before that lane this
        /// property was read by nothing (only this declaration and the Alerts page's escalation
        /// &lt;select&gt; named it) and the dispatcher had no channel routing at all. Since
        /// 2026-09-25 (alert-routing-wiring) it is read in exactly one place,
        /// <c>AlertRouting.EscalationPick</c>, which falls back to <see cref="PrimaryChannel"/> when
        /// this is blank (ARW-D4=A, so "Empty = same as primary" above is literally true), and both
        /// picks go through the same routing decision (a pick that cannot deliver falls back to the
        /// global route with a Warning). The tests that hold it, by their real names, in
        /// <c>Tests/SQLTriage.Tests/EscalationChannelRoutingTests.cs</c>:
        /// <c>NullEmptyAndWhitespace_stillFanOutToEveryChannel_theFailClosedTrap</c>,
        /// <c>ANonEmptyChannel_routesToThatChannelOnly</c>,
        /// <c>TheEngineHandsTheAlertsEscalationChannelToTheDispatcher</c> and
        /// <c>ABlankEscalationChannel_followsThePrimaryPick</c>.</para>
        ///
        /// <para><see cref="PrimaryChannel"/>, the twin this property waited on, is wired too (same
        /// lane). That both are read only in <c>AlertRouting</c> is enforced from the compiled IL by
        /// <c>ChannelRoutingPropertyCensusTests.EveryChannelRoutingPropertyIsEitherWiredOrKnowinglyNot</c>.</para>
        /// </summary>
        [JsonPropertyName("escalationChannel")]
        public string? EscalationChannel { get; set; }

        /// <summary>
        /// Minutes an alert must be unacknowledged before escalating.
        /// Only used when EscalationThresholdEvents == 0 (time-based escalation).
        /// </summary>
        [JsonPropertyName("escalationAfterMinutes")]
        public int EscalationAfterMinutes { get; set; } = 30;

        // ── IQR Baseline ───────────────────────────────────────────────

        /// <summary>
        /// When true, this alert participates in IQR-based dynamic baseline learning.
        /// Set false for binary/SLA alerts (missed backups, failed jobs, blocking).
        /// Set true for continuous metrics (CPU %, memory, PLE, wait stats).
        /// </summary>
        [JsonPropertyName("canBaseline")]
        public bool CanBaseline { get; set; } = false;

        /// <summary>
        /// How the number this alert's query returns relates to the quantity its thresholds
        /// describe. Absent (the default, and the case for every alert that does not say
        /// otherwise) means the query already returns that quantity, and the number is compared
        /// as-is.
        ///
        /// <para><see cref="CumulativeCounterKind"/> means the query returns a RUNNING TOTAL that
        /// only climbs while the SQL Server service stays up: a PERF_COUNTER_BULK_COUNT row from
        /// sys.dm_os_performance_counters (every "/sec" counter is one of these - cntr_type
        /// 272696576, read live off .\NEW2022 on 2026-08-23), or a SUM over sys.dm_os_wait_stats.
        /// Such a number is NOT a rate. It has to be differenced against the previous sample and
        /// divided by the elapsed time before it can be compared to a rate threshold, and until a
        /// previous sample exists there is no rate to compare.</para>
        /// </summary>
        [JsonPropertyName("valueKind")]
        public string? ValueKind { get; set; }

        /// <summary>The one <see cref="ValueKind"/> value the evaluator acts on.</summary>
        public const string CumulativeCounterKind = "cumulative_counter";

        /// <summary>
        /// True when this alert's query returns a running total rather than the quantity the
        /// thresholds describe, so the evaluator must difference it across two samples.
        /// </summary>
        [JsonIgnore]
        public bool IsCumulativeCounter =>
            string.Equals(ValueKind, CumulativeCounterKind, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether this alert is an outage symptom (a person feels it) or a diagnostic cause, as the
        /// operator's file states it. DISPLAY ONLY: shipped on every catalogue alert and merged into existing
        /// installs (AlertDefinitionMigrator.MergeableProperties), but routing never reads it. The send rule
        /// reads <see cref="IsCause"/>, which answers from the EMBEDDED catalogue by id (ProductSignalKinds),
        /// so a hand edit here cannot silence an outage alert. A custom alert has no kind and always notifies
        /// (AlertRouting.ShouldNotify). Guards: SignalKindMergeTests, NotifyPolicyCensusTests.</summary>
        [JsonPropertyName("signalKind")]
        public string? SignalKind { get; set; }

        /// <summary>The <see cref="SignalKind"/> value of a diagnostic cause alert.</summary>
        public const string CauseKind = "cause";

        /// <summary>The <see cref="SignalKind"/> value of an outage symptom alert.</summary>
        public const string SymptomKind = "symptom";

        /// <summary>True only for a catalogue alert whose PRODUCT kind is cause (ProductSignalKinds, read from
        /// the embedded catalogue by id). A custom id or a missing catalogue gives false, so the alert
        /// notifies: fail open.</summary>
        [JsonIgnore]
        public bool IsCause => SQLTriage.Data.Services.ProductSignalKinds.IsCause(Id);

        /// <summary>
        /// When true, this alert uses DMVs or features that require on-premises SQL Server
        /// (or SQL Server on IaaS). It will be silently skipped on Azure SQL DB (EngineEdition 5)
        /// and Azure SQL Managed Instance (EngineEdition 8).
        /// Default false — safe to run everywhere. Mark true for alerts using sys.dm_os_*,
        /// sys.dm_server_*, sp_configure, xp_cmdshell, etc.
        /// </summary>
        [JsonPropertyName("requiresOnPrem")]
        public bool RequiresOnPrem { get; set; } = false;

        // ── Baseline deviation ─────────────────────────────────────────

        /// <summary>
        /// When > 0, also fire this alert when the current value is this many percent above the 7-day average
        /// from the cache. Requires a matching queryId in the time-series cache. 0 = disabled.
        /// </summary>
        [JsonPropertyName("baselineDeviationPercent")]
        public double BaselineDeviationPercent { get; set; } = 0;

        /// <summary>
        /// The dashboard queryId to pull 7-day baseline data from (e.g. "live.cpu").
        /// Required when BaselineDeviationPercent > 0.
        /// </summary>
        [JsonPropertyName("baselineQueryId")]
        public string? BaselineQueryId { get; set; }

        /// <summary>The series name within that query to average (e.g. "CPU %"). Empty = average all series.</summary>
        [JsonPropertyName("baselineSeries")]
        public string? BaselineSeries { get; set; }

        // ── Reporting ─────────────────────────────────────────────────

        /// <summary>
        /// ⚠ <b>READ BY NOTHING, deliberately (lane alert-routing-wiring, 2026-09-25).</b> This was the
        /// editor's "Include in daily summary email" tick. It never had a reader, and SQLTriage sends
        /// no daily summary email at all: the only daily summary is the portal document
        /// an OPT-OUT (ARW-D5=C), so it is replaced by <see cref="ExcludeFromDailySummary"/>. Wiring
        /// this tick instead would have been opt-in, and 79 of the 80 shipped alerts ship it false,
        /// so every existing summary would have dropped to at most one alert on the day it deployed.
        /// The property stays on the model so an installed file round-trips the value it already
        /// has (the <c>DurationSeconds</c> precedent, pinned in <c>AlertSustainDurationTests</c>).
        /// Pinned by <c>AlertDailySummaryControlTests.TheOldDailySummaryTick_isDocumentedAsUnread</c>.
        /// </summary>
        [JsonPropertyName("includeInDailySummary")]
        public bool IncludeInDailySummary { get; set; }

        /// <summary>
        /// When true, this alert is LEFT OUT of the portal daily summary's alert list (full edition
        /// only; the community edition has no daily summary and does not offer the control). Default
        /// false, so every alert is included, which is what every install published before this
        /// property existed: an absent property reads false, so no migration is needed and no
        /// existing summary changes on upgrade (ARW-D5=C, ruled 2026-09-25). When any active alert is
        /// left out, the published document says how many (<c>alertsOmitted</c>), so the document never
        /// reads as a complete list (ARW-D6=A). The portal does not show that count yet (R12).
        ///
        /// <para>Read in one place, <c>DailySummaryPublisher.IncludedInDailySummary</c>, called from
        /// the one place alerts enter the document. An alert whose definition cannot be found, or
        /// whose lookup fails, is INCLUDED. Pinned by <c>DailySummaryAlertFilterTests</c> (full) and
        /// <c>AlertDailySummaryControlTests</c> (both profiles).</para>
        /// </summary>
        [JsonPropertyName("excludeFromDailySummary")]
        public bool ExcludeFromDailySummary { get; set; }
    }

    // ── Operational / Maintenance Windows ──────────────────────────────

    /// <summary>Days of the week on which a window is active (flags enum for multi-select).</summary>
    [Flags]
    public enum WindowDays
    {
        None = 0,
        Monday = 1,
        Tuesday = 2,
        Wednesday = 4,
        Thursday = 8,
        Friday = 16,
        Saturday = 32,
        Sunday = 64,
        Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
        Weekend = Saturday | Sunday,
        All = Weekdays | Weekend
    }

    /// <summary>
    /// A time-range window with a day-of-week mask.
    /// Times are stored as HH:mm (local server time).
    /// </summary>
    public class AlertTimeWindow
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = false;

        /// <summary>HH:mm — start of the window (inclusive).</summary>
        [JsonPropertyName("startTime")]
        public string StartTime { get; set; } = "08:00";

        /// <summary>HH:mm — end of the window (inclusive). If less than StartTime, wraps midnight.</summary>
        [JsonPropertyName("endTime")]
        public string EndTime { get; set; } = "18:00";

        /// <summary>Bitmask of active days.</summary>
        [JsonPropertyName("days")]
        public WindowDays Days { get; set; } = WindowDays.Weekdays;

        /// <summary>Returns true if right now falls within this window.</summary>
        public bool IsActive()
        {
            if (!Enabled) return false;
            var now = DateTime.Now;
            var dayFlag = now.DayOfWeek switch
            {
                DayOfWeek.Monday => WindowDays.Monday,
                DayOfWeek.Tuesday => WindowDays.Tuesday,
                DayOfWeek.Wednesday => WindowDays.Wednesday,
                DayOfWeek.Thursday => WindowDays.Thursday,
                DayOfWeek.Friday => WindowDays.Friday,
                DayOfWeek.Saturday => WindowDays.Saturday,
                DayOfWeek.Sunday => WindowDays.Sunday,
                _ => WindowDays.None
            };
            if ((Days & dayFlag) == WindowDays.None) return false;

            if (!TimeSpan.TryParse(StartTime, out var start)) return false;
            if (!TimeSpan.TryParse(EndTime, out var end)) return false;
            var nowTs = now.TimeOfDay;
            return start <= end
                ? nowTs >= start && nowTs <= end
                : nowTs >= start || nowTs <= end; // overnight wrap
        }
    }

    /// <summary>
    /// Root config for operational and maintenance windows.
    /// Persisted inside notification-channels.json under "alertWindows".
    /// </summary>
    public class AlertWindowConfig
    {
        /// <summary>
        /// Operational window — all alerts fire during this window.
        /// Outside this window only AlwaysAlert alerts fire.
        /// Disabled = no restriction (all alerts fire at all times).
        /// </summary>
        [JsonPropertyName("operationalWindow")]
        public AlertTimeWindow OperationalWindow { get; set; } = new();

        /// <summary>
        /// Maintenance window — ALL alerts are suppressed, including AlwaysAlert ones.
        /// Can also be activated on demand via <see cref="MaintenanceActiveUntil"/>.
        /// </summary>
        [JsonPropertyName("maintenanceWindow")]
        public AlertTimeWindow MaintenanceWindow { get; set; } = new();

        /// <summary>
        /// If set and in the future, maintenance mode is active regardless of the scheduled window.
        /// Set by "Start maintenance now for X minutes".
        /// </summary>
        [JsonPropertyName("maintenanceActiveUntil")]
        public DateTime? MaintenanceActiveUntil { get; set; }

        /// <summary>True if a manual maintenance period is currently running.</summary>
        [JsonIgnore]
        public bool IsManualMaintenanceActive =>
            MaintenanceActiveUntil.HasValue && MaintenanceActiveUntil.Value > DateTime.Now;

        /// <summary>True if any form of maintenance is currently active.</summary>
        [JsonIgnore]
        public bool IsMaintenanceActive => IsManualMaintenanceActive || MaintenanceWindow.IsActive();

        /// <summary>True if an alert should fire, given window config and the alert's AlwaysAlert flag.</summary>
        public bool ShouldFire(bool alwaysAlert)
        {
            if (IsMaintenanceActive) return false;
            if (!OperationalWindow.Enabled) return true;   // no restriction configured
            if (OperationalWindow.IsActive()) return true; // inside operational hours
            return alwaysAlert;                            // outside hours — only if alwaysAlert
        }
    }

    public class AlertThresholds
    {
        [JsonPropertyName("warning")]
        public double? Warning { get; set; }

        [JsonPropertyName("critical")]
        public double? Critical { get; set; }
    }

    // ── Runtime Alert State ─────────────────────────────────────────────

    public enum AlertStatus
    {
        Active,
        Acknowledged,
        Resolved
    }

    public class AlertState
    {
        /// <summary>The severity of this episode's last notification (lane alert-cadence-tiers, A9), so a rise inside an
        /// open episode (Warning to Critical) is sent at once instead of waiting for the reminder. In memory only: a
        /// restart loses it, and the next reminder carries the current severity.</summary>
        public string? LastNotifiedSeverity { get; set; }

        public string AlertId { get; set; } = string.Empty;
        public string AlertName { get; set; } = string.Empty;
        public string ServerName { get; set; } = string.Empty;
        public string Severity { get; set; } = string.Empty;
        public AlertStatus Status { get; set; } = AlertStatus.Active;
        public double LastValue { get; set; }

        /// <summary>
        /// The threshold actually crossed, or NULL when the firing condition carried none
        /// (gate fix C3, 2026-08-05). See <see cref="AlertNotification.ThresholdValue"/>.
        /// </summary>
        public double? ThresholdValue { get; set; }

        /// <summary>Name of the <c>AlertBasisKind</c> member that fired. Empty when unrecorded.</summary>
        public string BasisKind { get; set; } = string.Empty;

        public int HitCount { get; set; } = 1;
        public DateTime FirstTriggered { get; set; } = DateTime.UtcNow;
        public DateTime LastTriggered { get; set; } = DateTime.UtcNow;
        public string Message { get; set; } = string.Empty;
        public DateTime? AcknowledgedAt { get; set; }
        public DateTime? ResolvedAt { get; set; }

        /// <summary>Set when this alert has been escalated to the escalation channel.</summary>
        public DateTime? EscalatedAt { get; set; }

        /// <summary>Which numeric threshold this cycle crossed ("Warning" or "Critical"), kept apart from Severity,
        /// which the declared-Critical floor may lift. Read by AlertRouting.ShouldNotify.</summary>
        public string ThresholdTier { get; set; } = "";

        /// <summary>True while the last dispatch decision withheld the channels (a quiet cause alert). false = notifies,
        /// the safe default for a state built anywhere else.</summary>
        public bool NotifyWithheld { get; set; }

        /// <summary>lane alert-restart-refire (INV-RR1, 2026-10-07). Set when this state was RELOADED from an open
        /// alert_history row at engine start (AlertEvaluationService.RehydrateOpenEpisodes), and cleared on the first
        /// BREACHING measurement in this process. While it is set nothing in this process has measured the episode:
        /// the portal urgent event does not fire for it (UrgentEventMonitor), and a measured clear that closes it is
        /// what lane client-visible-triage labels "orphaned"; and the first re-notify waits max(cooldown, check period)
        /// (INV-RN1, AlertEvaluationService.NotifyFiringCycle), so it must stay set until that first breaching
        /// measurement. Null for every state built from a measurement. Not persisted. Guard: AlertRestartRefireTests.</summary>
        public DateTime? RehydratedAtUtc { get; set; }

        public bool IsEscalated => EscalatedAt.HasValue;
    }

    public class AlertHistoryRecord
    {
        public long Id { get; set; }
        public string AlertId { get; set; } = string.Empty;
        public string AlertName { get; set; } = string.Empty;
        public string ServerName { get; set; } = string.Empty;
        public string Severity { get; set; } = string.Empty;
        public double Value { get; set; }

        /// <summary>
        /// The threshold actually crossed, or NULL when the firing condition carried none
        /// (gate fix C3, 2026-08-05). Two bases carry one — FixedThreshold and LearnedBaseline;
        /// a trend, a baseline deviation and an unrecorded condition do not. The alert_history
        /// column is REAL NOT NULL and predates this, so a null is stored as 0 and reconstructed
        /// as null from <see cref="BasisKind"/>; the stored 0 is a column filler and no reader
        /// interprets it as a measurement.
        /// </summary>
        public double? ThresholdValue { get; set; }

        /// <summary>Name of the <c>AlertBasisKind</c> member that fired. Empty for rows written
        /// before the column existed, which is why it is never treated as "no threshold".</summary>
        public string BasisKind { get; set; } = string.Empty;

        public string Status { get; set; } = "Active";
        public int HitCount { get; set; } = 1;
        public DateTime FirstTriggered { get; set; }
        public DateTime LastTriggered { get; set; }
        public DateTime? AcknowledgedAt { get; set; }
        public DateTime? ResolvedAt { get; set; }
        public string Message { get; set; } = string.Empty;
        // IR-5: incident lifecycle
        /// <summary>open | acknowledged | root_caused | closed</summary>
        public string IncidentState { get; set; } = "open";
        public DateTime? IncidentStateUpdatedAt { get; set; }
        public string? IncidentStateUpdatedBy { get; set; }
        public string? IncidentNotes { get; set; }
    }
}
