/* In the name of God, the Merciful, the Compassionate */

using System;
using Microsoft.Extensions.Configuration;

namespace SQLTriage.Data
{
    /// <summary>
    /// I3 one timeout (lane bundle-client-reported-sqltriage-bugs, D4): THE command timeout of an Audit Assessment check.
    /// It is the larger of <see cref="FloorSeconds"/> and
    /// <c>QueryTimeoutSeconds</c> (appsettings.json; shown read-only on Settings as "Query Timeout (seconds)"; default
    /// <see cref="DefaultSeconds"/>). Until this lane every check ran with a hard-coded 30 s, so a user who raised the
    /// timeout to 300 still saw Query Store checks time out at 30 (client report, 19 Oct). <c>Orchestrator:DefaultTimeoutSeconds</c>
    /// (the DevTools-only "Default Timeout (sec)") stays the dashboard orchestrator's own and is not read here.
    /// Dashboard panels read the same value (<see cref="PanelSeconds"/>, QueryExecutor) with no floor, under the 30 s timeout of
    /// the server pipeline (ResilienceService): a higher value does not give a panel longer, and a lower one cuts it short.
    ///
    /// <para>Every check-path <c>CommandTimeout</c> assignment either reads <see cref="Resolve"/> or sits on the
    /// allow-list, with its reason, in <c>CheckTimeoutCensusTests</c> (a Roslyn census over the check-path files; it
    /// reads syntax, not characters). A new site on those files that does neither turns that census red.</para>
    /// </summary>
    public static class CheckTimeout
    {
        /// <summary>The configuration key of the Settings "Query Timeout (seconds)" value (appsettings.json).</summary>
        public const string ConfigKey = "QueryTimeoutSeconds";

        /// <summary>The value when the key is absent or not a number (the page shows 60 then).</summary>
        public const int DefaultSeconds = 60;

        /// <summary>A check never gets less than this, whatever the setting says (the old fixed value).</summary>
        public const int FloorSeconds = 30;

        /// <summary>
        /// The check timeout for the configuration as it is now: max(<paramref name="minimumSeconds"/>, the configured value).
        /// An absent key reads as <see cref="DefaultSeconds"/>, the value the Settings page shows; an unreadable value (not a
        /// number) reads as absent. <paramref name="minimumSeconds"/> is for a read that needs more than a check's floor (the
        /// plan-cache read). <paramref name="capSeconds"/> is for a run with its own budget, so one stuck command cannot
        /// outlast it (QuickCheckRunner); a cap wins over the minimum.
        /// </summary>
        public static int Resolve(IConfiguration? configuration, int minimumSeconds = FloorSeconds, int? capSeconds = null)
        {
            var seconds = Math.Max(minimumSeconds, ConfiguredSeconds(configuration, out _));
            return capSeconds is { } cap ? Math.Min(seconds, cap) : seconds;
        }

        /// <summary>The value as written. INVARIANT (GAP-5): a value that is not a number reads as absent, everywhere: the ONE
        /// reader of the key (CheckTimeoutValueTests), through the shared tolerant integer reader <see cref="ConfigInt"/>.
        /// <paramref name="unreadable"/> tells the validator to warn.</summary>
        internal static int ConfiguredSeconds(IConfiguration? configuration, out bool unreadable) =>
            ConfigInt.Read(configuration, ConfigKey, DefaultSeconds, out unreadable);

        /// <summary>A dashboard panel's command timeout. Zero (no limit at all) and a negative (SqlCommand throws) read as absent.</summary>
        public static int PanelSeconds(IConfiguration? configuration)
        {
            var configured = ConfiguredSeconds(configuration, out _);
            return configured > 0 ? configured : DefaultSeconds;
        }
    }
}
