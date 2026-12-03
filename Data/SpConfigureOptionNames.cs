/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SQLTriage.Data
{
    /// <summary>
    /// THE INVARIANT (lane sp-configure-partial-name-class, meta
    /// resolve to sp_configure option X is X. Every app site keyed on an sp_configure option name either
    /// (a) REFUSES any name that is not exactly a known option name (letter case aside) before anything is
    /// rendered or stored, and then uses the canonical spelling (<see cref="TryExact"/>: the renderer, the
    /// corpus template build, the template identity), or (b) treats every name that COULD resolve to X as
    /// X, failing closed on characters it cannot reason about (<see cref="CouldResolveTo"/>: the free-SQL
    /// guard DangerousExecGuard, the value bounds, the cost-threshold refusal).
    ///
    /// <para>Why (PROVED on NEW2022 and OLD2017 by lane ctfp-partial-name, 2026-10-08): sys.sp_configure
    /// takes @configname varchar(35), ignores U+0000 inside it, best-fits non-ASCII letters, and picks the
    /// ONE visible option whose name is LIKE '%' + @configname + '%' (substring; '%', '_' and '[' live; no
    /// exact-match tie-break). So EXEC sp_configure 'cmdshell', 1 sets xp_cmdshell.</para>
    ///
    /// <para>Guarded by SpConfigureNameCensusTests: part 1 enumerates every product method that reads a
    /// ConfigName, parses rendered sp_configure text or loads a known option name, from the IL, and reads
    /// which of these two predicates (or which other class) covers it from the site's [SpConfigureSite] mark; part 2 drives each tier with every
    /// partial name; part 3 checks <see cref="CouldResolveTo"/> against the census's own matcher.</para>
    /// </summary>
    [SpConfigureSite(SpConfigureSiteKind.Downstream, SpConfigureSiteProfile.Both, "declares Known, the set TryExact reads", Gate = "SQLTriage.Data.SpConfigureOptionNames.TryExact", Target = CensusMarkTarget.TypeInitializer)]
    public static class SpConfigureOptionNames
    {
        /// <summary>The engine's argument length: sys.sp_configure declares @configname varchar(35) and cuts what it is given.</summary>
        public const int NameLength = 35;

        /// <summary>
        /// Every sp_configure option name, spelled exactly as the engine reports it. Source: meta
        /// evidence/ctfp-partial-name-2026-10-08/orchestrator/names-new2022.txt (sys.configurations on
        /// NEW2022, read 2026-10-08; 97 names). The 77 names OLD2017 reports the same day are all in it.
        /// A name the engine adds later is refused by <see cref="TryExact"/> until it is added here.
        /// </summary>
        public static readonly IReadOnlyList<string> Known = Array.AsReadOnly(new[]
        {
            "access check cache bucket count", "access check cache quota", "Ad Hoc Distributed Queries",

            "ADR cleaner retry timeout (min)", "ADR Cleaner Thread Count", "ADR Preallocation Factor",

            "affinity I/O mask", "affinity mask", "affinity64 I/O mask", "affinity64 mask", "Agent XPs",

            "allow filesystem enumeration", "allow polybase export", "allow updates", "automatic soft-NUMA disabled",

            "backup checksum default", "backup compression algorithm", "backup compression default",

            "blocked process threshold (s)", "c2 audit mode", "clr enabled", "clr strict security",

            "column encryption enclave type", "common criteria compliance enabled",

            "contained database authentication", "cost threshold for parallelism", "cross db ownership chaining",

            "cursor threshold", "Data processed daily limit in TB", "Data processed monthly limit in TB",

            "Data processed weekly limit in TB", "Database Mail XPs", "default full-text language",

            "default language", "default trace enabled", "disallow results from triggers", "EKM provider enabled",

            "external scripts enabled", "external xtp dll gen util enabled", "filestream access level",

            "fill factor (%)", "ft crawl bandwidth (max)", "ft crawl bandwidth (min)", "ft notify bandwidth (max)",

            "ft notify bandwidth (min)", "hadoop connectivity", "hardware offload config",

            "hardware offload enabled", "hardware offload mode", "index create memory (KB)",

            "in-doubt xact resolution", "lightweight pooling", "locks", "max degree of parallelism",

            "max full-text crawl range", "max RPC request params (KB)", "max server memory (MB)",

            "max text repl size (B)", "max worker threads", "media retention", "min memory per query (KB)",

            "min server memory (MB)", "nested triggers", "network packet size (B)", "Ole Automation Procedures",

            "open objects", "openrowset auto_create_statistics", "optimize for ad hoc workloads", "PH timeout (s)",

            "polybase enabled", "polybase network encryption", "precompute rank", "priority boost",

            "query governor cost limit", "query wait (s)", "recovery interval (min)", "remote access",

            "remote admin connections", "remote data archive", "remote login timeout (s)", "remote proc trans",

            "remote query timeout (s)", "Replication XPs", "scan for startup procs", "server trigger recursion",

            "set working set size", "show advanced options", "SMO and DMO XPs", "suppress recovery model errors",

            "tempdb metadata memory-optimized", "transform noise words", "two digit year cutoff", "user connections",

            "user options", "version high part of SQL Server", "version low part of SQL Server", "xp_cmdshell"
        });

        private static readonly Dictionary<string, string> ByName =
            Known.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// True when <paramref name="name"/> IS a known option name, letter case aside (ordinal, no trim,
        /// no cut, no wildcard semantics); <paramref name="canonical"/> is then the engine's own spelling,
        /// which is what a caller renders or stores. Predicate (a) of the invariant.
        /// </summary>
        [SpConfigureSite(SpConfigureSiteKind.Exact, SpConfigureSiteProfile.Both, "predicate (a) itself")]
        public static bool TryExact(string? name, out string canonical)
        {
            canonical = string.Empty;
            if (name is null || !ByName.TryGetValue(name, out var found)) return false;
            canonical = found;
            return true;
        }

        /// <summary>
        /// True when SQL Server's sp_configure COULD resolve <paramref name="name"/> to the option
        /// <paramref name="option"/>. Predicate (b) of the invariant. Moved unchanged from
        /// RemediationRecommendedValues.IsCostThresholdSetting (lane ctfp-partial-name) and parameterised.
        ///
        /// <para>Precisely: cut the name to its first 35 characters and trim spaces (U+0020; every other
        /// whitespace character is outside printable ASCII and fails closed below). Empty: false. Any
        /// character outside printable ASCII U+0020..U+007E (non-ASCII, NUL, any other control character)
        /// or a '[': TRUE, fail closed, because the engine's varchar conversion, its ignorable collation
        /// characters and LIKE bracket classes are not emulated. Otherwise true when the case-insensitive
        /// LIKE pattern '%' + name + '%' ('%' any run, '_' any one character, everything else literal)
        /// matches <paramref name="option"/>. It deliberately OVER-approximates: it ignores the engine's
        /// one-match rule and it trims, so a name that counts but the engine would reject is refused
        /// harmlessly.</para>
        ///
        /// <para>Linear time: a NonBacktracking regex. A backtracking regex built the same way took over 20 s
        /// on a 34-character '%_%_...%z' name (measured 2026-10-08 under .NET Framework).</para>
        /// </summary>
        [SpConfigureSite(SpConfigureSiteKind.Could, SpConfigureSiteProfile.Both, "predicate (b) itself")]
        public static bool CouldResolveTo(string? name, string option)
        {
            if (name is null) return false;
            var cut = (name.Length > NameLength ? name.Substring(0, NameLength) : name).Trim(' ');
            if (cut.Length == 0) return false;

            var pattern = new StringBuilder(cut.Length * 2);
            foreach (var c in cut)
            {
                if (c < ' ' || c > '~' || c == '[') return true;   // fail closed (see above)
                pattern.Append(c switch { '%' => ".*", '_' => ".", _ => Regex.Escape(c.ToString()) });
            }
            return Regex.IsMatch(option, pattern.ToString(),
                RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
