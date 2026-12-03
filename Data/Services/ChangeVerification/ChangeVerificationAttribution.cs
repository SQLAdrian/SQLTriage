/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SQLTriage.Data.Services.FixText;

namespace SQLTriage.Data.Services.ChangeVerification;

/// <summary>
/// THE ATTRIBUTION MAP (brief I3, R6): which metrics each <see cref="FixClass"/> watches. INVARIANT: every FixClass maps to
/// at least one metric family; the census Gated/ChangeVerificationAttributionCensusTests enumerates the enum by
/// reflection and goes RED for a class with none (mutation m2). Server-wide waits are NOT attributed to query-class steps
/// (C10: they would name every step). A database-scoped metric matches only the steps on that database.
/// </summary>
public static class ChangeVerificationAttribution
{
    // Lane change-plan-4 (M13): the opt-in Extended Events query families watch the same query-class steps as Query Store.
    private static readonly MetricFamily[] QueryStore = { MetricFamily.QsAvgDurationMs, MetricFamily.QsAvgCpuMs, MetricFamily.QsRegressedQueries,
        MetricFamily.XeQueryAvgDurationMs, MetricFamily.XeQueryAvgCpuMs };

    public static readonly IReadOnlyDictionary<FixClass, IReadOnlyList<MetricFamily>> Map = new Dictionary<FixClass, IReadOnlyList<MetricFamily>>
    {
        [FixClass.MaxServerMemory] = new[] { MetricFamily.PageLifeExpectancy, MetricFamily.AvailableOsMemoryMb, MetricFamily.MemoryGrantsPending },
        [FixClass.OptimizeForAdHoc] = new[] { MetricFamily.PlanCacheMb, MetricFamily.SingleUsePlans, MetricFamily.SingleUsePlansMb },
        // Server-wide defaults: every database's backups. The checksum default moves the checksum flag and the duration; the
        // compression default the compressed size and the duration. The uncompressed size follows the data, so no step
        // watches it.
        [FixClass.BackupChecksumDefault] = new[] { MetricFamily.BackupChecksum, MetricFamily.BackupDurationS },
        [FixClass.BackupCompressionDefault] = new[] { MetricFamily.BackupCompressedMb, MetricFamily.BackupDurationS },
        [FixClass.LogGrowth] = new[] { MetricFamily.AutogrowthPerHour, MetricFamily.DiskFreePercent },
        [FixClass.FileAutogrowth] = new[] { MetricFamily.AutogrowthPerHour, MetricFamily.DiskFreePercent },
        [FixClass.MissingIndex] = QueryStore,
        [FixClass.ImplicitConversion] = QueryStore,
        [FixClass.StaleStatistics] = QueryStore.Append(MetricFamily.XeRecompilesPerMin).ToArray(),
        [FixClass.HeapForwarding] = QueryStore,
        [FixClass.Spill] = QueryStore.Append(MetricFamily.MemoryGrantsPending).Append(MetricFamily.XeSpillsPerMin).ToArray(),
        [FixClass.MemoryGrant] = QueryStore.Append(MetricFamily.MemoryGrantsPending).Append(MetricFamily.XeSpillsPerMin).ToArray(),
        // Lane change-plan-2b (2026-10-21). tempdb's data files: the tempdb PAGELATCH waiters and the PAGELATCH wait time
        // (server-wide; TempdbFiles is not a query class, so Waits_are_never_attributed_to_a_query_class_step allows it).
        // Neither class is a growth class: no AutogrowthPerHour here (the StepsWatching catch-all arm would name the step for
        // every growth), and StoredStep.File stays null for both.
        [FixClass.TempdbFiles] = new[] { MetricFamily.TempdbWaitersAvg, MetricFamily.TempdbWaitersMax, MetricFamily.PagelatchMsPerSec },
        // Forced parameterization: its database's Query Store families, and the plan cache it is meant to shrink.
        [FixClass.ForcedParameterization] = QueryStore.Concat(new[] { MetricFamily.PlanCacheMb, MetricFamily.SingleUsePlans, MetricFamily.SingleUsePlansMb,
            MetricFamily.XeRecompilesPerMin }).ToArray(),
    };

    /// <summary>Families scoped to one database: they match a step only on the same database (ignoring case). Disk headroom
    /// is read per database and volume, so a growth step names only the volumes holding ITS database's files.</summary>
    public static bool IsDatabaseScoped(MetricFamily f) =>
        f is MetricFamily.QsAvgDurationMs or MetricFamily.QsAvgCpuMs or MetricFamily.QsRegressedQueries or MetricFamily.AutogrowthPerHour
            or MetricFamily.DiskFreePercent
            or MetricFamily.XeQueryAvgDurationMs or MetricFamily.XeQueryAvgCpuMs or MetricFamily.XeSpillsPerMin or MetricFamily.XeRecompilesPerMin
            // Stage B1b (M13): per column, so database-scoped; but NO fix class maps to them (no plan step changes a column's
            // contents), so StepsWatching names no step and the report's block says so (GuardedCaptureText.NoStepChangesColumn).
            or MetricFamily.ProfiledMaxLength or MetricFamily.ProfiledNullPercent;

    public static IReadOnlyList<MetricFamily> Watched(FixClass c) => Map.TryGetValue(c, out var f) ? f : Array.Empty<MetricFamily>();

    /// <summary>Every step of the plan that watches the metric, in plan order. Never a guess: a step is named only when its
    /// class maps to the family and, for a database-scoped family, it is on that database. Autogrowth is matched by FILE
    /// (F1): a LogGrowth step watches only its database's LOG-file events (<paramref name="isLogFile"/> true, EventClass 93);
    /// a FileAutogrowth step only the file it changes (<see cref="StoredStep.File"/>). An autogrowth row whose file or kind
    /// is unknown names no growth step. Guard: Gated/ChangeVerificationAttributionCensusTests.</summary>
    public static IReadOnlyList<StoredStep> StepsWatching(MetricFamily family, string? database, IEnumerable<StoredStep> steps,
        string? file = null, bool? isLogFile = null) =>
        steps.Where(s => Watched(s.Class).Contains(family)
                         && (!IsDatabaseScoped(family) || Eq(s.Database, database))
                         && (family != MetricFamily.AutogrowthPerHour || s.Class switch
                         {
                             FixClass.LogGrowth => isLogFile == true,
                             FixClass.FileAutogrowth => s.File is { } f && Eq(f, file),
                             _ => true,
                         }))
             .ToList();

    private static bool Eq(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
