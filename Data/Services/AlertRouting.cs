/* In the name of God, the Merciful, the Compassionate */

using SQLTriage.Data.Models;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// THE ONE PLACE an alert definition's channel pick is read (lane alert-routing-wiring,
    ///
    /// <para><b>THE INVARIANTS.</b> (I-1) Every notification sent for an alert definition is routed
    /// by this resolver: the firing notification (<c>AlertEvaluationService.DispatchNotification</c>)
    /// takes <see cref="FiringPick"/>, the escalation (<c>AlertEvaluationService.DispatchEscalation</c>)
    /// takes <see cref="EscalationPick"/>, and both hand the pick to the one routing decision in
    /// <c>NotificationChannelService.DispatchAsync</c>. No call site reads
    /// <see cref="AlertDefinition.PrimaryChannel"/> or <see cref="AlertDefinition.EscalationChannel"/>
    /// itself. (I-2) <b>A blank pick means today's route, never no route:</b> null, empty and
    /// whitespace all return null here, and null means every enabled channel that meets its
    /// minimum severity, and email only when Send email on trigger is ticked. All 80 shipped alerts
    /// carry a blank pick.</para>
    ///
    /// <para><b>The guards, by their real names.</b> The wiring is pinned at engine level by
    /// <c>EscalationChannelRoutingTests.TheEngineHandsTheAlertsPrimaryChannelToTheFiringDispatcher</c>
    /// (T3) and <c>EscalationChannelRoutingTests.ABlankEscalationChannel_followsThePrimaryPick</c> (T4).
    /// That this class is the only reader is enforced from the compiled IL by
    /// <c>ChannelRoutingPropertyCensusTests.EveryChannelRoutingPropertyIsEitherWiredOrKnowinglyNot</c>:
    /// a read of either property in any other product method goes red and names that method.</para>
    ///
    /// <para>(I-5) The send rule (<see cref="ShouldNotify"/>) and the email rule
    /// (<see cref="FiringEmailWanted"/>, <see cref="EscalationEmailWanted"/>) are decided here too.</para>
    /// </summary>
    internal static class AlertRouting
    {
        /// <summary>The channel the alert's FIRING notification is routed to: the trimmed
        /// <see cref="AlertDefinition.PrimaryChannel"/>, or null for a blank pick (the global route).</summary>
        internal static string? FiringPick(AlertDefinition alert) => Trimmed(alert.PrimaryChannel);

        /// <summary>The channel the alert's ESCALATION is routed to: the trimmed
        /// <see cref="AlertDefinition.EscalationChannel"/>, else <see cref="FiringPick"/> (ARW-D4=A:
        /// "Empty = same as primary", which the model has always documented). Null only when both
        /// are blank, which is the global route.</summary>
        internal static string? EscalationPick(AlertDefinition alert)
            => Trimmed(alert.EscalationChannel) ?? FiringPick(alert);

        /// <summary>THE ONE PLACE an alert's send-or-withhold decision is made (INV-Q1). Pure. With quiet cause
        /// alerts on, a cause alert is recorded and shown but not sent, unless this cycle crossed its own
        /// numeric Critical on a fixed basis, it escalated, or the operator ticked NotifyEvenIfCause. A symptom,
        /// a missing kind or an unknown kind always notifies. Guards: AlertRoutingShouldNotifyTests (every
        /// branch) and NotifyPolicyCensusTests (callers, from IL).</summary>
        internal static bool ShouldNotify(AlertDefinition alert, bool? quietCauseAlerts,
                                          string thresholdTier, string basisKind, bool isEscalation)
        {
            if (isEscalation) return true;                 // an escalation is the operator's own opt-in
            if (quietCauseAlerts != true) return true;     // undecided (null) and off behave as before
            if (!alert.IsCause) return true;               // symptom, missing or unknown kind: always notifies
            if (alert.NotifyEvenIfCause) return true;      // per-alert opt-in
            return thresholdTier == "Critical"             // this cycle crossed the alert's own numeric Critical...
                && basisKind == nameof(AlertBasisKind.FixedThreshold);   // ...on a fixed basis; a declared-Critical lift is not a crossing
        }

        /// <summary>THE ONE PLACE a firing notification's email admission is decided (INV-E1). With the global
        /// route undecided (null) or off this is the alert's own Send email on trigger tick, as before.
        /// Guard: EmailRouteTests.</summary>
        internal static bool FiringEmailWanted(AlertDefinition alert, bool? emailNotifyingAlerts)
            => alert.SendEmail || emailNotifyingAlerts == true;

        /// <summary>An escalation emails only when the global route is on; undecided or off: never on the blank
        /// route, as before. Guard: EmailRouteTests.</summary>
        internal static bool EscalationEmailWanted(bool? emailNotifyingAlerts) => emailNotifyingAlerts == true;

        private static string? Trimmed(string? pick)
            => string.IsNullOrWhiteSpace(pick) ? null : pick.Trim();
    }
}
