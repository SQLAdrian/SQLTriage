/* In the name of God, the Merciful, the Compassionate */

// Lane live-timeline-chips-4b (step 4b of the Live Sessions timeline; meta
// The alerts behind the chip strip, read by the page and passed in, as 4a's LiveTileRules are (the chips inject nothing).

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Models;

namespace SQLTriage.Components.Shared
{
    /// <summary>
    /// The three alerts the chips colour by (C4: the EFFECTIVE thresholds, user edits included, through
    /// <see cref="LiveTileLayout.Level"/>; never a literal): cpu_os_usage (the CPU chip), tempdb_space_used (the tempdb chip)
    /// and os_paging (the memory pressure chip, C3-H1's R11). The AG chip reads the tiles' own rules (R7). A null alert is
    /// missing from the catalogue; <see cref="Loaded"/> false: the store is damaged or an alert is missing (row T3).
    /// <see cref="LearnedLimits"/>: as <see cref="LiveTileRules.LearnedLimits"/> (row T4: the chips add no text for it).
    /// </summary>
    public sealed record LiveChipRules(bool Loaded, bool LearnedLimits, LiveTileAlert? CpuOsUsage, LiveTileAlert? TempdbSpaceUsed,
        LiveTileAlert? OsPaging)
    {
        /// <summary>The three alert ids, in slot order (C3-H1; the other alerts on a chip measure are reasoned in the 6(c) census).</summary>
        public static readonly IReadOnlyList<string> AlertIds = new[] { "cpu_os_usage", "tempdb_space_used", "os_paging" };

        /// <summary>No alerts loaded (row T3's shape).</summary>
        public static readonly LiveChipRules None = new(false, false, null, null, null);

        /// <summary>The three slots in <see cref="AlertIds"/>' order (row T1 loops over them; no alert is named by hand).</summary>
        public IReadOnlyList<LiveTileAlert?> Alerts => new[] { CpuOsUsage, TempdbSpaceUsed, OsPaging };

        /// <summary>
        /// The rules from the alert store, exactly as <see cref="LiveTileRules.From"/> reads them: <paramref name="get"/> is
        /// AlertDefinitionService.GetAlert (side-effect free), <paramref name="storeDamaged"/> its IsStoreDamaged,
        /// <paramref name="baselineOn"/> UserSettingsService.GetAlertBaselineEnabled.
        /// </summary>
        public static LiveChipRules From(Func<string, AlertDefinition?> get, bool storeDamaged, bool baselineOn)
        {
            if (get == null) throw new ArgumentNullException(nameof(get));
            if (storeDamaged) return None with { LearnedLimits = baselineOn };
            var defs = AlertIds.Select(get).ToArray();
            LiveTileAlert? Of(AlertDefinition? a) => a == null ? null
                : new LiveTileAlert(a.Id, a.Name, a.Enabled, a.Thresholds?.Warning, a.Thresholds?.Critical, a.Operator);
            bool deviation = defs.Any(a => a != null && a.BaselineDeviationPercent > 0 && !string.IsNullOrEmpty(a.BaselineQueryId));
            return new LiveChipRules(defs.All(a => a != null), baselineOn || deviation, Of(defs[0]), Of(defs[1]), Of(defs[2]));
        }
    }
}
