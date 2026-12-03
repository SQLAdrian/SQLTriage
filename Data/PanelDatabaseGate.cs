/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Data
{
    /// <summary>
    /// The runtime rule for whether ONE dashboard panel may run, given what is known about the databases it
    /// requires. <c>DynamicDashboard.razor</c>'s <c>PanelDatabaseAvailable</c> calls <see cref="IsAvailable"/>,
    /// and <c>DashboardPresenceGateTests</c> calls the same method for every shipped panel, so the census asserts
    /// the rule the dashboard runs rather than a copy of it.
    ///
    /// <para><b>Two kinds of requirement.</b> A dashboard's own <c>requiresDatabase</c>, inherited by every panel
    /// that leaves its own field unset (or repeats the same name), is resolved once per server by the
    /// dashboard (<c>CheckRequiredDatabaseAsync</c>). A panel's DISTINCT requirement (a non-empty name that is
    /// not the dashboard's) used to be accepted by the schema and then ignored: the panel ran whatever its
    /// dashboard's state. Since lane dashboards-sqlwatch-absent-db (critic C4) it is resolved through
    /// <see cref="OptionalDatabaseGuard"/> and a panel whose requirement is known unmet does not run and shows
    /// the I6 text instead. That is how <c>livewaits</c>' two SQLWATCH panels are gated without hiding the
    /// whole Live Wait Stats dashboard from the nav on every server that has no SQLWATCH.</para>
    ///
    /// <para><b>Fail-open while pending</b>, like the dashboard gate: a panel is excluded only once its
    /// requirement is KNOWN unmet (false), never while the answer is still null. The guard under
    /// <c>QueryExecutor</c> is what still refuses the open in that window.</para>
    /// </summary>
    public static class PanelDatabaseGate
    {
        /// <summary>
        /// The database this panel's gate is keyed on: its own <c>requiresDatabase</c> when set, else its
        /// dashboard's. Null when there is none, or when the panel opted out with <c>""</c>.
        /// </summary>
        public static string? RequirementOf(string? panelRequiresDatabase, string? dashboardRequiresDatabase)
        {
            var effective = panelRequiresDatabase ?? dashboardRequiresDatabase;
            return string.IsNullOrEmpty(effective) ? null : effective;
        }

        /// <summary>True when the panel names a requirement of its own that is not its dashboard's.</summary>
        public static bool IsDistinctPanelRequirement(string? panelRequiresDatabase, string? dashboardRequiresDatabase) =>
            !string.IsNullOrEmpty(panelRequiresDatabase)
            && !string.Equals(panelRequiresDatabase, dashboardRequiresDatabase, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether a panel can run. <paramref name="dashboardRequirementAvailable"/> is the dashboard gate's
        /// answer (null = not yet known). <paramref name="panelRequirementAvailable"/> answers for a DISTINCT
        /// panel requirement by database name (null = not yet known).
        /// </summary>
        public static bool IsAvailable(
            string? panelRequiresDatabase,
            string? dashboardRequiresDatabase,
            bool? dashboardRequirementAvailable,
            Func<string, bool?> panelRequirementAvailable)
        {
            var effective = RequirementOf(panelRequiresDatabase, dashboardRequiresDatabase);
            if (effective == null) return true; // opted out, or nothing is required
            if (IsDistinctPanelRequirement(panelRequiresDatabase, dashboardRequiresDatabase))
                return panelRequirementAvailable(effective) != false;
            return dashboardRequirementAvailable != false;
        }

        /// <summary>Every distinct panel requirement among <paramref name="panels"/>, each once.</summary>
        public static IReadOnlyList<string> DistinctPanelRequirements(IEnumerable<PanelDefinition> panels, string? dashboardRequiresDatabase) =>
            panels
                .Where(p => IsDistinctPanelRequirement(p.RequiresDatabase, dashboardRequiresDatabase))
                .Select(p => p.RequiresDatabase!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}
