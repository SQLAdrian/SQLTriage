/* In the name of God, the Merciful, the Compassionate */
#nullable enable
using System;

namespace SQLTriage.Data.Services
{
    /// <summary>
    /// Lane desktop-borrows-service-licence-tier (INV-B6): EVERY sentence a window says about a verified host's licence lives
    /// here, one named member per sentence, so a wording ruling is a one-file edit. The wording is PROVISIONAL until Adrian
    /// rules on it (brief section 3, re-cut per H5: each sentence names the host from <see cref="HostRole.HostName"/> /
    /// <see cref="HostRole.HostShortName"/>, so a server console started with --server is never called the service).
    ///
    /// <para>Kept in Data/ on purpose: the publish tripwire refuses licence words in the shipped component markup, and the
    /// components only call these members. Every member takes a <see cref="ServiceTier"/>, a label type nothing that decides
    /// accepts (INV-B1). Guards: BorrowedLicenceTests (the sentences per tier and host kind) and
    /// BorrowedLicenceReaderCensusTests (this type is the one place outside the display members that may name ServiceTier).</para>
    /// </summary>
    internal static class ServiceTierCopy
    {
        /// <summary>B-BADGE text: "Full (service)", "Full demo (service)", "Full (server console)".</summary>
        internal static string BadgeText(ServiceTier tier, string? hostKind)
            => (tier == ServiceTier.FullDemoService ? "Full demo (" : "Full (") + ShortLabel(hostKind) + ")";

        /// <summary>B-BADGE title.</summary>
        internal static string BadgeTitle(ServiceTier tier, string? hostKind)
            // TEXT T3, approved by Adrian 2026-12-03: "for one SQL instance" dropped, the free edition is unlimited (A7).
            => HostOnThisPc(hostKind) + " " + Holds(tier) + ". This window shows its results. Audits you start here use your own Free licence.";

        /// <summary>B-PILL: replaces the Free-tier pill beside a verified Full host. <paramref name="freeChecks"/> is the
        /// window's own loaded check count; when it is not known yet (0) the count clause is left out, never guessed. The
        /// hidden-instance count line is gone: the free edition hides no instance (lane bundle-community-public-download A7).</summary>
        internal static string PillText(ServiceTier tier, string? hostKind, int freeChecks)
            // TEXT T3, approved by Adrian 2026-12-03: "for one SQL instance" dropped, the free edition is unlimited (A7).
            => HostOnThisPc(hostKind)
               + (tier == ServiceTier.FullDemoService ? " runs the Full audit on a demo licence." : " runs the Full audit.")
               + " Its results show here. Audits you start in this window use your own Free licence"
               + (freeChecks > 0 ? " (" + freeChecks + " checks)." : ".");

        /// <summary>B-ACTIVATE: added under the card's own tier line, which stays the window's own.</summary>
        internal static string CardLine(ServiceTier tier, string? hostKind)
            => HostOnThisPc(hostKind) + " " + Holds(tier) + ". Activating here licenses your own Windows account only.";

        /// <summary>B-NOTICE: the tier clause of the deferred-monitoring notice when the lease names a Full state.</summary>
        internal static string NoticeClause(ServiceTier tier)
            => tier == ServiceTier.FullDemoService ? " It runs a Full demo licence." : " It runs at the Full tier.";

        private static string Holds(ServiceTier tier)
            => tier == ServiceTier.FullDemoService ? "is running a Full demo licence" : "is licensed Full";

        private static string HostOnThisPc(string? hostKind) => HostRole.Capitalised(HostRole.HostName(hostKind)) + " on this PC";

        /// <summary>"service" or "server console": the host's short name without its article.</summary>
        private static string ShortLabel(string? hostKind)
        {
            var s = HostRole.HostShortName(hostKind);
            return s.StartsWith("the ", StringComparison.Ordinal) ? s.Substring(4) : s;
        }
    }
}
