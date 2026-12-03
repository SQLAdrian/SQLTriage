/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;

namespace SQLTriage.Data.Services.PlanProbe;

/// <summary>
/// The pinned <c>probe_key</c> values of corpus checks declaring <c>method: plan-probe</c> (lane plan-warnings-per-query,
/// 2026-10-14, invariant S1-I1). A check with one of these keys is executed by the plan probe (one shared plan-cache read,
/// <see cref="PlanCacheReader"/>, parsed by <see cref="PlanXmlParser"/>), NOT by its <c>## Query</c>; the query stays in
/// the check only for older apps, which do not know the method. A plan-probe check whose key is not in this list is a SKIP
/// that names the key, never a PASS and never the fallback query (CheckExecutionService). Guard: PlanProbeBuilderTests.
/// </summary>
public static class PlanProbeKeys
{
    /// <summary>The corpus frontmatter value of <c>method</c> for these checks.</summary>
    public const string Method = "plan-probe";

    /// <summary>A column implicitly converted inside a scan/seek predicate, where the plan says it cost a seek.</summary>
    public const string ImplicitConversion = "plan.implicit-conversion";

    /// <summary>A cursor in a cached plan (sp_Blitz 66's working set).</summary>
    public const string Cursor = "plan.cursor";

    /// <summary>A function or arithmetic over a column of the scanned object, inside a scan's predicate.</summary>
    public const string NonSargable = "plan.non-sargable";

    /// <summary>A scalar user-defined function called by a cached statement, with its executions and CPU.</summary>
    public const string ScalarUdf = "plan.scalar-udf";

    /// <summary>A cached plan whose statement carries a NoJoinPredicate (accidental cross join) or a ColumnsWithNoStatistics
    /// warning (SQLT-CUSTOM-PLAN-WARNINGS; lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25).</summary>
    public const string Warnings = "plan.warnings";

    /// <summary>A statement of a costly cached plan (sp_Blitz 66's set) that does a RID or key lookup
    /// (SQLT-BLITZ-KEY-RID-LOOKUP-IN-CACHED-PLAN; lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25).</summary>
    public const string KeyLookup = "plan.key-lookup";

    /// <summary>A statement of a costly cached plan (sp_Blitz 66's set) that carries the optimizer's missing-index group
    /// (SQLT-BLITZ-MISSING-INDEX-IN-CACHED-PLAN; lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25).</summary>
    public const string MissingIndex = "plan.missing-index";

    /// <summary>Every key this app version knows.</summary>
    public static readonly IReadOnlyCollection<string> Known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ImplicitConversion, Cursor, NonSargable, ScalarUdf, Warnings,
        KeyLookup, MissingIndex,
    };

    /// <summary>True when <paramref name="method"/> is <see cref="Method"/> (case-insensitive).</summary>
    public static bool IsPlanProbe(string? method) => string.Equals(method, Method, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when this app version knows <paramref name="probeKey"/> (trimmed, case-insensitive).</summary>
    public static bool IsKnown(string? probeKey) => probeKey != null && Known.Contains(probeKey.Trim());
}
