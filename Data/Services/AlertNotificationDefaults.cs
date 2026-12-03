/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using SQLTriage.Data;
using System.Text.Json;
using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>Which parts of the alert-notification banner show (lane service-first-U3, INV-E2, 0327 ruling, E28a), and for
    /// the nowhere part how many enabled alerts reach no channel and whether that is because no channel is on (lane
    /// bundle-alert-channels-and-sealed-secrets A1).</summary>
    internal sealed record AlertBannerState(bool ShowRecommended, bool ShowNowhereToGo, bool ShowCommunityOptIn,
                                            int AlertsReachingNowhere = 0, bool NoChannelOn = false);

    /// <summary>The banner's nowhere count: how many ENABLED alert definitions reach no notification channel, and whether
    /// any of them reaches none because no channel is switched on (<see cref="AlertNotificationDefaults.CountReachingNowhere"/>).</summary>
    internal readonly record struct NowhereTally(int Alerts, bool NoChannelOn)
    {
        internal static readonly NowhereTally None = new(0, false);
    }

    /// <summary>
    /// The pure half of the alert-notification banner (Components/Shared/AlertNotificationBanner.razor): which parts
    /// show, and the one write an Accept or Keep makes. Existing installs get a one-time question and nothing is
    /// changed behind the operator's back (the 0327 ruling). Guards: AlertNotificationDefaultsTests (behaviour) and
    /// AlertNotificationBannerRenderTests (markup).
    /// </summary>
    internal static class AlertNotificationDefaults
    {
        /// <summary>Pure: which banner parts show. The recommended and no-channel parts render only in a build with
        /// the Operations module, and every part only for manage_alerts (the component checks both). The community
        /// part shows on an existing install (a server configured) whose switch is undecided. The nowhere part shows
        /// when alerts are on and at least one enabled alert reaches no channel (<paramref name="nowhere"/>, counted by
        /// <see cref="CountReachingNowhere"/>), not merely when no channel is on (lane bundle-alert-channels-and-sealed-secrets
        /// A1). Guard: NowhereToGoRoutingBannerTests.</summary>
        internal static AlertBannerState Compute(AlertGlobalDefaults d, NowhereTally nowhere,
                                                 bool remindLater, bool nowhereDismissed,
                                                 bool communityBuild = false, bool existingInstall = false)
            => new(!remindLater && (d.QuietCauseAlerts is null || d.EmailNotifyingAlerts is null),
                   !nowhereDismissed && d.Enabled && nowhere.Alerts > 0,
                   communityBuild && d.CommunityAlertChecks is null && existingInstall && !remindLater,
                   nowhere.Alerts, nowhere.NoChannelOn);

        /// <summary>
        /// THE BANNER'S COUNT (INV-E2; lane bundle-alert-channels-and-sealed-secrets A1, rulings R-H1/R-H2): the enabled
        /// alerts whose FIRING notification reaches no channel. Each alert's inputs come only from
        /// <see cref="AlertRouting.FiringPick"/> and <see cref="AlertRouting.FiringEmailWanted"/> (never the definition's
        /// own routing properties: NotifyPolicyCensusTests Item4, ChannelRoutingPropertyCensusTests), kind Opened, at every
        /// runtime severity it can fire at (<see cref="AlertEvaluationService.RuntimeSeverity"/>, the critical one only when
        /// the alert has a critical threshold). It counts when ANY of them gives
        /// <see cref="NowhereVerdict.NoChannelOn"/> or <see cref="NowhereVerdict.SmtpOnlyEmailNotWanted"/>;
        /// <paramref name="routeVerdict"/> is <c>NotificationChannelService.RouteVerdict</c>, the dispatcher's own judgement.
        /// Not counted, said here on purpose: escalations (their own pick and email rule) and engine notices (no definition).
        /// Guard: NowhereToGoRoutingBannerTests.
        /// </summary>
        internal static NowhereTally CountReachingNowhere(IEnumerable<AlertDefinition> enabledAlerts, bool? emailNotifyingAlerts,
            Func<string?, bool, string?, AlertNotificationKind, NowhereVerdict> routeVerdict)
        {
            var count = 0;
            var noChannelOn = false;
            foreach (var alert in enabledAlerts.Where(a => a.Enabled))
            {
                var pick = AlertRouting.FiringPick(alert);
                var email = AlertRouting.FiringEmailWanted(alert, emailNotifyingAlerts);
                var nowhere = false;
                foreach (var critical in alert.Thresholds?.Critical is null ? new[] { false } : new[] { false, true })
                {
                    // The firing notification carries the runtime severity lowercased (BuildFiringNotification).
                    var verdict = routeVerdict(AlertEvaluationService.RuntimeSeverity(alert, critical).ToLowerInvariant(),
                                               email, pick, AlertNotificationKind.Opened);
                    if (verdict == NowhereVerdict.NoChannelOn) { nowhere = true; noChannelOn = true; }
                    else if (verdict == NowhereVerdict.SmtpOnlyEmailNotWanted) nowhere = true;
                }
                if (nowhere) count++;
            }
            return new NowhereTally(count, noChannelOn);
        }

        /// <summary>The nowhere part's words when channels are on but some enabled alerts reach none (in-app, lane-ruled
        /// wording A1, listed for overrule). With no channel on the component keeps its own sentence.</summary>
        internal static string NowhereText(int alerts)
            => alerts == 1
                ? "Alerts are running, but 1 enabled alert reaches no notification channel, so nobody is told when it fires."
                : $"Alerts are running, but {alerts} enabled alerts reach no notification channel, so nobody is told when they fire.";

        /// <summary>Accept writes both true; Keep writes both false. The written value is the remembered decision.
        /// A damaged store is refused and said. One audit row per decision, written only when it was saved.</summary>
        internal static (StoreWriteOutcome Outcome, string? Refusal) Decide(AlertDefinitionService defs, AuditLogService? audit,
                                                                            bool accept, string? changedBy)
        {
            if (defs.IsStoreDamaged) return (StoreWriteOutcome.WriteFailed, defs.DescribeStoreRecovery());
            // Round A3-4 (row A3-4-R3): the two fields are set on what the service holds NOW (UpdateGlobalDefaultsField),
            // never on a copy made here and sent whole, so a setting saved by another holder survives. `old` is read
            // only (the audit row): the service edits its own copy and never changes the object it handed out.
            // Guard: A3FixAlertEditTests.
            var old = defs.GetGlobalDefaults();
            var outcome = defs.UpdateGlobalDefaultsField(d => { d.QuietCauseAlerts = accept; d.EmailNotifyingAlerts = accept; });   // Decide: its two fields
            if (outcome == StoreWriteOutcome.Saved)
                audit?.LogConfigurationChange("AlertNotificationDefaults", accept ? "Accept" : "Decline",
                    $"quiet={old.QuietCauseAlerts?.ToString() ?? "unset"}, email={old.EmailNotifyingAlerts?.ToString() ?? "unset"}",
                    $"quiet={accept}, email={accept}", changedBy);
            return (outcome, null);
        }

        /// <summary>THE ONE WRITE of the community switch "Watch my servers and pop up alerts" (INV-N1, Q11 a), shared by
        /// the Settings > General card and the banner's one-time notice. Switching on also sets quiet cause alerts when
        /// they are undecided, in the same write. A damaged store is refused and said; one audit row when saved.</summary>
        internal static (StoreWriteOutcome Outcome, string? Refusal) SetCommunityChecks(AlertDefinitionService defs, AuditLogService? audit,
                                                                                       bool on, string? changedBy)
        {
            if (defs.IsStoreDamaged) return (StoreWriteOutcome.WriteFailed, defs.DescribeStoreRecovery());
            // Round A3-4 (row A3-4-R3): as Decide. The switch, and quiet cause alerts when they are undecided, are set
            // on what the service holds NOW; "undecided" is read there too, under the service's lock.
            // Guard: A3FixAlertEditTests.
            var old = defs.GetGlobalDefaults();
            var outcome = defs.UpdateGlobalDefaultsField(d =>
            {
                d.CommunityAlertChecks = on;   // SetCommunityChecks: the switch
                if (on && d.QuietCauseAlerts is null) d.QuietCauseAlerts = true;
            });
            if (outcome == StoreWriteOutcome.Saved)
                audit?.LogConfigurationChange("AlertChecksCommunity", on ? "SwitchOn" : "SwitchOff",
                    old.CommunityAlertChecks?.ToString() ?? "unset", on.ToString(), changedBy);
            return (outcome, null);
        }

        /// <summary>A copy of the defaults through their own JSON contract, so a property added later is copied too.
        /// THE ONE COPY HELPER of AlertGlobalDefaults: AlertDefinitionService.UpdateGlobalDefaultsField edits this copy, and
        /// /alerts shows one (its FreshGlobalDefaults).</summary>
        internal static AlertGlobalDefaults Clone(AlertGlobalDefaults d)
            => JsonSerializer.Deserialize<AlertGlobalDefaults>(JsonSerializer.Serialize(d, AlertDefinitionService.JsonOptions),
                   AlertDefinitionService.JsonOptions)!;
    }
}
