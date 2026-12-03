/* In the name of God, the Merciful, the Compassionate */
namespace SQLTriage.Data.Services;

/// <summary>
/// THE ONE RULE for which cached statements a cost ranking leaves out as MONITORING (lane hotspots-own-queries,
/// 2026-10-13). Constants ONLY, and deliberately no methods: every <see cref="CodeHotspotsSql"/> member must stay a
/// <c>const</c> folded into one string at each use site, because CodeHotspotsSharedRuleTests reads those strings from
/// the compiled IL.
///
/// <para>INVARIANT: every app reader of the plan cache or Query Store that ranks or totals query cost treats monitoring
/// statements by this ONE rule, through this ONE helper, never a hand-copied filter; and nothing is hidden silently:
/// wherever the rule removes statements, the same view says how many and how much CPU it removed. The rule is the
/// Query Store rule QS-TOOLING-EXCLUSION, the id the shipped Query Store panels carry in their QS-RULES markers
/// (the rules file it comes from is private, so it is not in the public tree). The plan cache (sys.dm_exec_query_stats) has no
/// is_internal_query, so here the rule is its two TEXT terms, applied to the STATEMENT text (the offset cut), never
/// to the whole batch text: one <c>sys.</c> anywhere in a client procedure would otherwise remove every statement
/// of it.</para>
///
/// <para>What it matches, in plain words (<see cref="Definition"/>): statements whose text contains <c>sys.</c>
/// (so a client query that reads a system view is left out too) or the text <c>sqltriage-qsf</c>. That is
/// monitoring and system-catalogue queries from ANY tool, SQLTriage included. What it does NOT catch: old
/// compatibility views (<c>sysobjects</c>, <c>master..sysdatabases</c>) and <c>xp_readerrorlog</c>, so some
/// monitoring statements, some of SQLTriage's among them, still count; and a leading <c>/* sqltriage-qsf */</c>
/// comment never reaches the statement text. So no figure on a page may call what it removes "SQLTriage's
/// own": the rule cannot tell one tool from another.</para>
///
/// <para>Guards (real class names): MonitoringStatementRuleParityTests (private tree only, like the rules file: the
/// two terms equal the file's rows), CodeHotspotsMonitoringFilterTests (each Code Hotspots query reads the flag from
/// <see cref="CodeHotspotsSql.Rows"/> once, over the cut statement, with no other copy of the terms),
/// CodeHotspotsCacheServiceTests (the delta view leaves flagged rows out and counts them) and
/// CodeHotspotsSharedRuleTests (both views read only the shared queries, and the page reads the reveal from both). Other readers that rank or total cost
/// do NOT apply this rule yet: they are counted in the lane's census and queued.</para>
/// </summary>
public static class MonitoringStatementRule
{
    /// <summary>LIKE pattern: the text contains <c>sys.</c> (the dot escaped as a one-character class).</summary>
    public const string SysTerm = "%sys[.]%";

    /// <summary>LIKE pattern: the text contains the marker <c>sqltriage-qsf</c>.</summary>
    public const string MarkerTerm = "%sqltriage-qsf%";

    /// <summary>The flag, 1 = monitoring, over the ONE named statement column <c>st.stmt</c> that
    /// <see cref="CodeHotspotsSql.Rows"/> cuts from its batch. A NULL statement (an encrypted object) is 0, so it
    /// counts.</summary>
    public const string IsMonitoring =
        "CASE WHEN st.stmt LIKE N'" + SysTerm + "' OR st.stmt LIKE N'" + MarkerTerm + "' THEN 1 ELSE 0 END";

    /// <summary>The headline a view shows beside the numbers it left out.</summary>
    public const string Headline = "Left out: monitoring and system-catalogue queries (any tool, SQLTriage included)";

    /// <summary>What the rule matches, in the rules file's own terms.</summary>
    public const string Definition =
        "Statements whose text contains \"sys.\" (so a client query that reads a system view is left out too) "
        + "or the text \"sqltriage-qsf\".";

    /// <summary>What the rule does not catch, said beside the definition.</summary>
    public const string NotCaught =
        "Not every monitoring query is caught: ones that read old views such as sysobjects, or call xp_readerrorlog, "
        + "still count.";
}
