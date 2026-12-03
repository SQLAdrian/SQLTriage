/* In the name of God, the Merciful, the Compassionate */
/*
 * MaintenanceResolution: the ONE map from a MAINTENANCE check id to its review-only script generator
 * on /maintenance-recommendations. Moved here from Remediation/CheckResolutionLookup.cs by lane
 * service-first-u5c (2026-10-09) because the fix engine (Data/Services/Remediation/**) is Compile-Removed
 * from the community build, while the free Audit Assessment page (Pages/QuickCheck.razor) still offers
 * "Generate remediation script..." for these three checks. Both readers call For():
 * CheckResolutionLookup.Resolve (full) and QuickCheck.razor (community). Keep it the only copy.
 */

using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services
{
    /// <summary>Which generator on /maintenance-recommendations resolves a MAINTENANCE check.</summary>
    public enum MaintenanceGenerator
    {
        /// <summary>MaintenanceScriptService.GenerateIndexMaintenanceScriptAsync.</summary>
        IndexFragmentation,
        /// <summary>MaintenanceScriptService.GenerateStatisticsUpdateScriptAsync.</summary>
        Statistics,
        /// <summary>MaintenanceScriptService.GenerateCheckDbScriptAsync.</summary>
        CheckDb,
    }

    public static class MaintenanceResolution
    {
        // The maintenance-check-id -> generator map. NOT guessed: each id was confirmed by
        // grepping corpus-v2/checks/*.md for the exact `id:` frontmatter (see S4 build report).
        // These three checks are corpus-ruled "maintenance work, not a state flip" — they
        // deliberately carry no RemediationTemplate/ResolvesCheckIds entry.
        private static readonly IReadOnlyDictionary<string, MaintenanceGenerator> Map =
            new Dictionary<string, MaintenanceGenerator>(StringComparer.Ordinal)
            {
                ["SQLT-CUSTOM-INDEX-FRAGMENTATION"] = MaintenanceGenerator.IndexFragmentation,
                ["SQLT-CUSTOM-STATISTICS-HEALTH"] = MaintenanceGenerator.Statistics,
                ["SQLT-BPCHK-DBCC-CHECKDB-STATUS"] = MaintenanceGenerator.CheckDb,
            };

        /// <summary>The generator that resolves <paramref name="checkId"/>, or null when it is not a maintenance check.</summary>
        public static MaintenanceGenerator? For(string? checkId)
            => !string.IsNullOrEmpty(checkId) && Map.TryGetValue(checkId, out var g) ? g : null;
    }
}
