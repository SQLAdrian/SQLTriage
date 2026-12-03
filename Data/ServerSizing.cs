/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;

namespace SQLTriage.Data
{
    /// <summary>
    /// THE recommended values computed from a server's measured size, compiled in BOTH profiles (lane
    /// change-plan-2-config-fix-templates, 2026-10-16, brief R2). Invariant I-C3: a computed recommendation has ONE
    /// formula in the app. The fix engine (RemediationRecommendedValues, Compile-Removed from community) and the
    /// FixText composer (both profiles) both call this class; neither keeps a second copy. Moved here, unchanged, for
    /// the same reason <see cref="SpConfigureOptionNames"/> moved out of the Remediation namespace.
    /// Guard: RemediationPrefillSeedingTests pins the numbers through RemediationRecommendedValues.MaxServerMemoryMb,
    /// and ObjectFixComposerTests pins them through the composer.
    /// </summary>
    public static class ServerSizing
    {
        /// <summary>
        /// Max server memory (MB), per Jonathan Kehayias's widely-used reservation formula: leave the
        /// OS 1 GB, plus 1 GB for every 4 GB of host RAM between 4 GB and 16 GB, plus 1 GB for every
        /// 8 GB above 16 GB. SQL Server gets what is left. ADRIAN REVIEWS AT MERGE REVIEW.
        ///
        /// <para>Null below 4 GB of host RAM: the reservation would leave SQL Server less than the
        /// engine's own documented minimum, so there is no honest cap to offer. Null when host RAM
        /// is unknown. The result is floored at 1024 MB so a small host can never be handed a cap
        /// that starves the engine, and it says nothing about what ELSE runs on the box — a shared
        /// host needs a smaller cap than this, which is why the operator confirms it.</para>
        /// </summary>
        public static int? MaxServerMemoryMb(int? physicalMemoryMb)
        {
            if (physicalMemoryMb is not int totalMb || totalMb < 4096) return null;

            var reservedMb = 1024;                                   // the OS floor
            var tierOneMb = Math.Min(totalMb, 16384) - 4096;         // the 4-16 GB band
            if (tierOneMb > 0) reservedMb += (tierOneMb / 4096) * 1024;
            var tierTwoMb = totalMb - 16384;                         // everything above 16 GB
            if (tierTwoMb > 0) reservedMb += (tierTwoMb / 8192) * 1024;

            var cap = totalMb - reservedMb;
            return cap < 1024 ? 1024 : cap;
        }

        /// <summary>
        /// The number of tempdb data files for a server with <paramref name="cpuCount"/> logical processors
        /// (sys.dm_os_sys_info.cpu_count): one per logical processor, at most 8 (lane change-plan-2b, 2026-10-21).
        /// Source (BELIEVE, Microsoft Learn, "tempdb database", section "Number of tempdb data files", not re-measured
        /// here): if the number of logical processors is less than or equal to eight, use the same number of data files;
        /// if it is greater than eight, use eight data files. Null when the processor count was not read or is not
        /// positive. The full-profile script ConfigScripts/Server Configuration and Hardening.sql:1117-1126 computes a
        /// different number (12 above 12 CPUs, 8 otherwise): queue item config-recommendation-computed-in-more-than-one-place.
        /// Guard: ObjectFixComposerTests.The_tempdb_file_count_is_one_per_processor_up_to_8.
        /// </summary>
        public static int? TempdbDataFileCount(long? cpuCount) =>
            cpuCount is long n && n > 0 ? (int)Math.Min(n, 8) : null;
    }
}
