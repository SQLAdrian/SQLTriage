/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using SQLTriage.Data.Services.PlanProbe;
using Xunit;

namespace SQLTriage.Tests.PlanProbe;

/// <summary>
/// <see cref="PlanProbeEvaluator"/>'s message contract (lane plan-warnings-per-query, parent design section 2): at most 500
/// characters, one line, offenders separated by "; ", worst (CPU) first, "+N more", and it ALWAYS ends with the
/// monitoring rule's left-out count and any coverage gap. Plus the per-class naming and the did-not-run outcomes.
/// </summary>
public sealed class PlanProbeEvaluatorTests
{
    private static PlanFindings Conv(params string[] cols) => new(
        cols.Select(c => new ImplicitConversionFinding(c, "nvarchar(20)")).ToList(),
        Array.Empty<NonSargableFinding>(), Array.Empty<string>(), Array.Empty<string>());

    private static PlanStatement Stmt(long cpu, PlanFindings? f, string? obj = null, string? gap = null,
        string snippet = "SELECT a, b FROM dbo.T WHERE c = @p") =>
        new("shop", obj, snippet, 10, cpu, f, gap);

    [Fact]
    public void Offenders_are_worst_first_capped_at_500_with_plus_N_more_and_the_tail_last()
    {
        var statements = Enumerable.Range(1, 40)
            .Select(i => Stmt(i * 1000, Conv($"shop.dbo.Table{i:D2}.SomeRatherLongColumnName{i:D2}"),
                snippet: $"SELECT col{i}, other_col FROM dbo.Table{i:D2} WHERE SomeRatherLongColumnName{i:D2} = @p\r\n  AND x = 1"))
            .Append(Stmt(5, null, gap: "plan not parseable: x"))
            .ToList();
        var snap = new PlanCacheSnapshot { LeftOut = 12, Statements = statements, FunctionStats = new Dictionary<string, FunctionCost>() };

        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ImplicitConversion, snap);

        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(40, o.Count);
        Assert.True(o.Message.Length <= PlanProbeEvaluator.MaxMessageChars, $"{o.Message.Length}: {o.Message}");
        Assert.DoesNotContain('\n', o.Message);
        Assert.DoesNotContain('\r', o.Message);
        Assert.Contains("; +", o.Message);
        Assert.Contains(" more.", o.Message);
        // Worst (CPU) first: the FIRST offender named is Table40. Whether Table39 also fits depends on the 500-char budget
        // (head + tail leave room for one or two of these long offenders), so when it is shown it must come after.
        var firstTable = o.Message.IndexOf("Table", StringComparison.Ordinal);
        Assert.Equal("Table40", o.Message.Substring(firstTable, 7));
        var t39 = o.Message.IndexOf("Table39", StringComparison.Ordinal);
        Assert.True(t39 < 0 || t39 > firstTable, "worst (CPU) first");
        Assert.Equal("shop.dbo.Table40.SomeRatherLongColumnName40", o.Detail[0].Split(' ')[0]);   // the log list is worst first too
        Assert.EndsWith("Left out 12 monitoring/system-catalogue statement(s). Not assessed: 1 statement plan(s) over a size cap or not parseable.",
            o.Message);
        Assert.Equal(40, o.Detail.Count);   // the fuller list goes to the log
    }

    [Fact]
    public void One_overlong_offender_is_cut_and_the_tail_survives()
    {
        var huge = Stmt(1, Conv("shop.dbo.T." + new string('x', 700)));
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ImplicitConversion,
            new PlanCacheSnapshot { LeftOut = 3, Statements = new[] { huge } });
        Assert.True(o.Message.Length <= PlanProbeEvaluator.MaxMessageChars);
        Assert.EndsWith("Left out 3 monitoring/system-catalogue statement(s).", o.Message);
    }

    [Fact]
    public void The_query_is_named_by_database_object_or_ad_hoc_and_a_snippet_of_at_most_60_characters()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.NonSargable, new PlanCacheSnapshot
        {
            Statements = new[]
            {
                Stmt(9, new PlanFindings(Array.Empty<ImplicitConversionFinding>(),
                    new[] { new NonSargableFinding("shop.dbo.Orders.OrderDate", "datepart") }, Array.Empty<string>(), Array.Empty<string>()),
                    obj: "dbo.usp_Report", snippet: new string('S', 90)),
                Stmt(1, new PlanFindings(Array.Empty<ImplicitConversionFinding>(),
                    new[] { new NonSargableFinding("shop.dbo.Customers.CustomerCode", "substring") }, Array.Empty<string>(), Array.Empty<string>())),
            },
        });
        Assert.Contains("datepart over shop.dbo.Orders.OrderDate in shop.dbo.usp_Report \"" + new string('S', 57) + "...\"", o.Message);
        Assert.Contains("substring over shop.dbo.Customers.CustomerCode in shop ad hoc \"SELECT", o.Message);
    }

    [Fact]
    public void Scalar_udf_names_the_function_with_executions_and_cpu_or_says_the_cost_was_not_read()
    {
        PlanFindings Udf() => new(Array.Empty<ImplicitConversionFinding>(), Array.Empty<NonSargableFinding>(),
            new[] { "shop.dbo.fn_OrderTotal" }, Array.Empty<string>());
        var withStats = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ScalarUdf, new PlanCacheSnapshot
        {
            Statements = new[] { Stmt(5, Udf()) },
            FunctionStats = new Dictionary<string, FunctionCost>(StringComparer.OrdinalIgnoreCase)
            { ["shop.dbo.fn_OrderTotal"] = new FunctionCost(123_456, 7_000_000) },
        });
        Assert.Equal(PlanProbeOutcomeKind.Offenders, withStats.Kind);
        Assert.Contains("shop.dbo.fn_OrderTotal (123,456 executions, 7,000 ms CPU)", withStats.Message);

        var noDmv = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ScalarUdf, new PlanCacheSnapshot { Statements = new[] { Stmt(5, Udf()) } });
        Assert.Contains("(cost not read)", noDmv.Message);
        Assert.Contains("needs SQL Server 2016", noDmv.Message);
        Assert.EndsWith("Left out 0 monitoring/system-catalogue statement(s).", noDmv.Message);
    }

    [Fact]
    public void Cursor_names_the_procedure_or_ad_hoc_and_the_cursor_type()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Cursor, new PlanCacheSnapshot
        {
            CursorPlans = new[]
            {
                new CursorPlanEntry("shop", "dbo.usp_CursorWalk", 50, new[] { "SnapShot" }, null, "CREATE PROCEDURE dbo.usp_CursorWalk AS"),
                new CursorPlanEntry("shop", null, 10, new[] { "Dynamic" }, null, "DECLARE c CURSOR FOR SELECT 1"),
                new CursorPlanEntry("shop", "dbo.usp_Clean", 99, Array.Empty<string>(), null),
            },
        });
        Assert.Equal(2, o.Count);
        // Live 2026-10-14 05:16 (OLD2017): an ad hoc cursor named only "ad hoc" told the reader nothing; the query is named.
        Assert.Contains("SnapShot cursor in shop.dbo.usp_CursorWalk \"CREATE PROCEDURE dbo.usp_CursorWalk AS\"; " +
                        "Dynamic cursor in shop ad hoc \"DECLARE c CURSOR FOR SELECT 1\"", o.Message);
    }

    [Fact]
    public void SQL_Servers_own_objects_in_system_databases_are_left_out_and_counted()
    {
        // Live 2026-10-14 05:16 (OLD2017): non-SARGable named msdb.dbo.sp_sqlagent_get_perf_counters, which no client can
        // change. Its OWN objects are left out (sp_BlitzCache @IgnoreSystemDBs); an ad hoc statement run in master is kept.
        var sysProc = new PlanStatement("msdb", "dbo.sp_sqlagent_get_perf_counters", "SELECT spi1.object_name", 10, 9000,
            new PlanFindings(Array.Empty<ImplicitConversionFinding>(),
                new[] { new NonSargableFinding("msdb.dbo.sysalerts.event_id", "isnull") }, Array.Empty<string>(), Array.Empty<string>()), null);
        var adHocInMaster = new PlanStatement("master", null, "SELECT COUNT(*) FROM dbo.T WHERE YEAR(d) = 2026", 10, 5000,
            new PlanFindings(Array.Empty<ImplicitConversionFinding>(),
                new[] { new NonSargableFinding("master.dbo.T.d", "datepart") }, Array.Empty<string>(), Array.Empty<string>()), null);
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.NonSargable,
            new PlanCacheSnapshot { LeftOut = 0, Statements = new[] { sysProc, adHocInMaster } });

        Assert.Equal(1, o.Count);
        Assert.DoesNotContain("sp_sqlagent_get_perf_counters", o.Message);
        Assert.Contains("datepart over master.dbo.T.d in master ad hoc", o.Message);
        Assert.Contains("Also 1 in SQL Server's own objects in master/msdb/model (not changeable, left out).", o.Message);
    }

    [Fact]
    public void Function_stats_are_summed_over_every_cached_plan_of_a_function()
    {
        // Gate 2026-10-14, finding 1 (PROVED live): dm_exec_function_stats had TWO rows for
        // SQLWATCH.dbo.ufn_sqlwatch_get_servername (342,130 and 202 executions); keeping the last showed "200 executions".
        var sums = PlanCacheReader.SumFunctionStats(new (string, long, long)[]
        {
            ("SQLWATCH.dbo.ufn_sqlwatch_get_servername", 342_130, 1_573_607),
            ("SQLWATCH.dbo.ufn_sqlwatch_get_servername", 202, 2_586),
            ("shop.dbo.fn_OrderTotal", 5, 10),
        });
        Assert.Equal(new FunctionCost(342_332, 1_576_193), sums["SQLWATCH.dbo.ufn_sqlwatch_get_servername"]);
        Assert.Equal(new FunctionCost(5, 10), sums["shop.dbo.fn_OrderTotal"]);
    }

    [Fact]
    public void Nothing_to_read_is_a_SKIP_that_says_so_never_a_clean_pass()
    {
        // Gate 2026-10-14, finding 5: a cache holding only monitoring statements gave "No ... in the top 0 cached statement(s)".
        foreach (var key in new[] { PlanProbeKeys.ImplicitConversion, PlanProbeKeys.NonSargable, PlanProbeKeys.ScalarUdf, PlanProbeKeys.Cursor, PlanProbeKeys.Warnings,
                                    PlanProbeKeys.KeyLookup, PlanProbeKeys.MissingIndex })
        {
            var o = PlanProbeEvaluator.Evaluate(key, new PlanCacheSnapshot { LeftOut = 7 });
            Assert.Equal(PlanProbeOutcomeKind.Skip, o.Kind);
            Assert.Contains("to assess once monitoring statements were left out.", o.Message);
            Assert.Contains("Left out 7 monitoring/system-catalogue statement(s).", o.Message);
        }
    }

    [Fact]
    public void A_plan_gone_from_the_cache_is_reported_as_gone_not_as_over_a_cap()
    {
        // Gate 2026-10-14, finding 2: two NULL plans were reported as "over the size cap or not parseable".
        var gone = new PlanStatement("shop", null, "SELECT 1", 1, 1, null, "no plan in the cache for this statement");
        var big = new PlanStatement("shop", null, "SELECT 2", 1, 1, null, "plan over the 2 MB cap");
        var ok = Stmt(10, Conv("shop.dbo.T.c"));
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ImplicitConversion,
            new PlanCacheSnapshot { LeftOut = 0, Statements = new[] { ok, gone, big } });
        Assert.EndsWith("Not assessed: 1 statement plan(s) no longer in the cache; 1 statement plan(s) over a size cap or not parseable.",
            o.Message);
    }

    [Fact]
    public void A_cursor_gap_says_plans_once()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Cursor, new PlanCacheSnapshot
        {
            CursorPlans = new[]
            {
                new CursorPlanEntry("shop", "dbo.usp_A", 50, new[] { "SnapShot" }, null),
                new CursorPlanEntry("shop", null, 10, Array.Empty<string>(), "plan not parseable"),
            },
        });
        Assert.Contains("Not assessed: 1 plan(s) over a size cap or not parseable.", o.Message);
        Assert.DoesNotContain("plan plan", o.Message);
    }

    /// <summary>
    /// Brief row W1 (gate finding R1, lane bundle-our-own-footprint-on-the-client-s-server): a set-B plan still cached for
    /// which SQL Server returned no whole-batch plan (<see cref="PlanCacheReader.NoWholeBatchPlanGap"/>) is counted APART from
    /// a plan that is gone and from a plan over a cap, for every key that reads working set B (one path: plan.cursor,
    /// plan.key-lookup, plan.missing-index). Each gap kind alone gives its own wording; all three give all three, in order.
    /// </summary>
    [Fact]
    public void Each_set_B_gap_kind_has_its_own_tail_wording()
    {
        var read = PlanB(Handle(0x07), 10, null, LookupStmt(0, "SELECT 3", "L"));
        CursorPlanEntry Gap(byte h, string gap) => new("shop", null, 1, Array.Empty<string>(), gap, "y", Handle(h));
        var gone = Gap(0x08, "no plan in the cache for this statement");
        var noWhole = Gap(0x09, PlanCacheReader.NoWholeBatchPlanGap);
        var big = Gap(0x0A, "plan over the 2 MB cap");
        var cases = new (CursorPlanEntry[] Plans, string Tail)[]
        {
            (new[] { read, gone }, "Not assessed: 1 plan(s) no longer in the cache."),
            (new[] { read, noWhole }, "Not assessed: 1 plan(s) still cached, for which SQL Server returned no whole-batch plan."),
            (new[] { read, big }, "Not assessed: 1 plan(s) over a size cap or not parseable."),
            (new[] { read, gone, noWhole, big }, "Not assessed: 1 plan(s) no longer in the cache; 1 plan(s) still cached, for which "
                + "SQL Server returned no whole-batch plan; 1 plan(s) over a size cap or not parseable."),
        };
        foreach (var key in new[] { PlanProbeKeys.Cursor, PlanProbeKeys.KeyLookup, PlanProbeKeys.MissingIndex })
            foreach (var (plans, tail) in cases)
            {
                var o = PlanProbeEvaluator.Evaluate(key, new PlanCacheSnapshot { CursorPlans = plans });
                Assert.True(o.Message.EndsWith(tail, StringComparison.Ordinal), $"{key}: '{o.Message}' does not end with '{tail}'");
                Assert.Equal(plans.Length - 1, o.Gaps);
            }
    }

    [Fact]
    public void Nothing_found_is_a_clean_pass_that_says_what_was_read()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.ImplicitConversion,
            new PlanCacheSnapshot { LeftOut = 4, Statements = new[] { Stmt(1, PlanFindings.None), Stmt(2, PlanFindings.None) } });
        Assert.Equal(PlanProbeOutcomeKind.Clean, o.Kind);
        Assert.Equal("No implicit conversion that costs an index seek in the top 2 cached statement(s) by CPU. Left out 4 monitoring/system-catalogue statement(s).",
            o.Message);
    }

    [Fact]
    public void When_no_plan_could_be_read_it_is_a_SKIP_never_a_pass()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.NonSargable, new PlanCacheSnapshot
        {
            Statements = new[] { Stmt(1, null, gap: "plan over the 2 MB cap"), Stmt(2, null, gap: "plan not parseable: x") },
        });
        Assert.Equal(PlanProbeOutcomeKind.Skip, o.Kind);
        Assert.Contains("none of the 2", o.Message);
    }

    [Fact]
    public void A_reader_skip_and_an_unknown_key_are_SKIPs()
    {
        Assert.Equal(PlanProbeOutcomeKind.Skip,
            PlanProbeEvaluator.Evaluate(PlanProbeKeys.Cursor, PlanCacheSnapshot.Skip("no VIEW SERVER STATE")).Kind);
        var u = PlanProbeEvaluator.Evaluate("plan.future", new PlanCacheSnapshot());
        Assert.Equal(PlanProbeOutcomeKind.Skip, u.Kind);
        Assert.Contains("plan.future", u.Message);
    }

    // ───────── plan.warnings (lane bundle-our-own-footprint-on-the-client-s-server, 2026-11-25; shape rows T3-1..T3-15) ─────────

    /// <summary>A 64-byte plan handle (the size sys.dm_exec_query_stats sends) whose first two bytes differ per plan.</summary>
    private static byte[] Handle(byte first)
    {
        var h = new byte[64];
        h[0] = 0x05; h[1] = first;
        return h;
    }

    private static string Hex(byte[] h) => "0x" + System.Convert.ToHexString(h);

    private static PlanFindings Warn(bool noJoin, params string[] noStatsColumns) =>
        PlanFindings.None with { Warnings = new PlanWarningFindings(noJoin, noStatsColumns.Length > 0, noStatsColumns) };

    [Fact]
    public void Plan_warnings_count_each_plan_once_worst_first_and_build_the_TSQL_offenders_column()
    {
        var h1 = Handle(0x01); var h2 = Handle(0x02); var h3 = Handle(0x03);
        var snap = new PlanCacheSnapshot
        {
            LeftOut = 3,
            Statements = new[]
            {
                // Plan 1, two statements, both warned (T1-9, T3-14): ONE plan; its CPU is its costliest statement's (the T-SQL's MAX).
                new PlanStatement("shop", "dbo.usp_Report", "SELECT MAX(a.v + b.w) FROM dbo.A a, dbo.B b", 2, 5_922_797, Warn(true), null, h1, 94),
                new PlanStatement("shop", "dbo.usp_Report", "SELECT COUNT_BIG(*) FROM dbo.C c JOIN dbo.A a", 2, 201_727, Warn(false, "shop.dbo.C.x"), null, h1, 240),
                // Plan 2: the costliest statement of the set, no warning: not counted.
                new PlanStatement("shop", null, "SELECT 1", 1, 9_000_000, PlanFindings.None, null, h2, 0),
                // Plan 3: ColumnsWithNoStatistics, ad hoc.
                new PlanStatement("shop", null, "SELECT COUNT_BIG(*) FROM dbo.C WHERE y > 3", 12, 860_948,
                    Warn(false, "shop.dbo.C.x", "shop.dbo.C.y"), null, h3, 0),
            },
        };

        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Warnings, snap);

        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(2, o.Count);
        Assert.StartsWith("2 found (cached plan(s) with a NoJoinPredicate or ColumnsWithNoStatistics warning) in the top 4 cached statement(s) by CPU: ", o.Message);
        var first = o.Message.IndexOf("NoJoinPredicate (accidental cross join) and ColumnsWithNoStatistics (shop.dbo.C.x) in shop.dbo.usp_Report \"SELECT MAX(a.v + b.w) FROM dbo.A a, dbo.B b\"", StringComparison.Ordinal);
        var second = o.Message.IndexOf("ColumnsWithNoStatistics (shop.dbo.C.x, shop.dbo.C.y) in shop ad hoc \"SELECT COUNT_BIG(*) FROM dbo.C WHERE y > 3\"", StringComparison.Ordinal);
        Assert.True(first > 0 && second > first, o.Message);
        Assert.EndsWith("Left out 3 monitoring/system-catalogue statement(s).", o.Message);

        // T3-8: the column in the T-SQL's own shape (C2-03): total = count; rows worst first: object = the handle as 0x upper
        // hex, kind query-plan, measure = ms CPU (integer division, as CONVERT(VARCHAR(40), cpu_us / 1000)), db and schema empty.
        var x = XDocument.Parse(o.OffendersXml!);
        Assert.Equal("offenders", x.Root!.Name.LocalName);
        Assert.Equal("2", (string?)x.Root.Attribute("total"));
        var rows = x.Root.Elements("o").Select(e => ((string?)e.Attribute("object"), (string?)e.Attribute("kind"),
            (string?)e.Attribute("measure"), (string?)e.Attribute("unit"), (string?)e.Attribute("db"), (string?)e.Attribute("schema"))).ToList();
        Assert.Equal(new[] { (Hex(h1), "query-plan", "5922", "ms CPU", "", ""), (Hex(h3), "query-plan", "860", "ms CPU", "", "") }, rows);
        Assert.All(x.Root.Elements("o"), e => Assert.InRange(((string?)e.Attribute("reason"))!.Length, 1, 160));

        // The app's one reader of the column (contract v1) reads every row and the total.
        var set = SQLTriage.Data.Services.FixText.OffenderContract.Read(o.OffendersXml);
        Assert.Equal(2, set.Total);
        Assert.Null(set.TotalError);
        Assert.All(set.Rows, r => { Assert.NotNull(r.Object); Assert.Null(r.RowError); Assert.Null(r.Error); });
    }

    [Fact]
    public void Plan_warnings_ties_on_CPU_are_ordered_by_plan_handle_as_the_TSQL_orders_them()
    {
        var hi = Handle(0xB0); var lo = Handle(0x0A);
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Warnings, new PlanCacheSnapshot
        {
            Statements = new[]
            {
                new PlanStatement("shop", null, "SELECT b", 1, 7_000, Warn(true), null, hi, 0),
                new PlanStatement("shop", null, "SELECT a", 1, 7_000, Warn(true), null, lo, 0),
            },
        });
        Assert.Equal(new[] { Hex(lo), Hex(hi) },
            XDocument.Parse(o.OffendersXml!).Root!.Elements("o").Select(e => (string?)e.Attribute("object")));
        Assert.True(o.Message.IndexOf("\"SELECT a\"", StringComparison.Ordinal) < o.Message.IndexOf("\"SELECT b\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_warnings_clean_says_what_was_read_and_has_no_offenders_column()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Warnings,
            new PlanCacheSnapshot { LeftOut = 4, Statements = new[] { Stmt(1, PlanFindings.None), Stmt(2, PlanFindings.None) } });
        Assert.Equal(PlanProbeOutcomeKind.Clean, o.Kind);
        Assert.Equal("No NoJoinPredicate or ColumnsWithNoStatistics plan warning in the top 2 cached statement(s) by CPU. Left out 4 monitoring/system-catalogue statement(s).",
            o.Message);
        Assert.Null(o.OffendersXml);
        Assert.Equal(2, o.PlansRead);
    }

    [Fact]
    public void Plan_warnings_key_is_trimmed_and_case_insensitive_and_system_objects_and_gaps_are_counted()
    {
        // T3-7: the key as a check may spell it. T3-4: a gap is counted in the tail. SQL Server's own objects are left out
        // and counted, as for every plan-probe class.
        Assert.True(PlanProbeKeys.IsKnown(" Plan.Warnings "));
        var o = PlanProbeEvaluator.Evaluate(" PLAN.Warnings ", new PlanCacheSnapshot
        {
            Statements = new[]
            {
                new PlanStatement("msdb", "dbo.sp_sysjob", "SELECT x", 1, 50_000, Warn(true), null, Handle(0x09), 0),
                new PlanStatement("shop", null, "SELECT 2", 1, 1, null, "no plan in the cache for this statement", Handle(0x08), 0),
                new PlanStatement("shop", null, "SELECT 3", 1, 10_000, Warn(true), null, Handle(0x07), 0),
            },
        });
        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(1, o.Count);
        Assert.DoesNotContain("sp_sysjob", o.Message);
        Assert.Contains("Also 1 in SQL Server's own objects in master/msdb/model (not changeable, left out).", o.Message);
        Assert.EndsWith("Not assessed: 1 statement plan(s) no longer in the cache.", o.Message);
        Assert.Equal("1", (string?)XDocument.Parse(o.OffendersXml!).Root!.Attribute("total"));
        Assert.Equal(1, o.Gaps);
    }

    [Fact]
    public void Plan_warnings_reader_skip_is_a_SKIP_with_no_offenders_column()
    {
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.Warnings, PlanCacheSnapshot.Skip("no VIEW SERVER STATE"));
        Assert.Equal(PlanProbeOutcomeKind.Skip, o.Kind);
        Assert.Null(o.OffendersXml);
    }

    [Fact]
    public void The_four_older_keys_build_no_offenders_column()
    {
        // T3-15: the converted check's column is new; the four keys' results are unchanged (their Offenders stay as today).
        var snap = new PlanCacheSnapshot
        {
            Statements = new[] { Stmt(10, Conv("shop.dbo.T.c") with { Warnings = new PlanWarningFindings(true, false, Array.Empty<string>()) }) },
            CursorPlans = new[] { new CursorPlanEntry("shop", "dbo.usp_A", 50, new[] { "SnapShot" }, null) },
        };
        foreach (var key in new[] { PlanProbeKeys.ImplicitConversion, PlanProbeKeys.NonSargable, PlanProbeKeys.ScalarUdf, PlanProbeKeys.Cursor })
            Assert.Null(PlanProbeEvaluator.Evaluate(key, snap).OffendersXml);
        Assert.NotNull(PlanProbeEvaluator.Evaluate(PlanProbeKeys.Warnings, snap).OffendersXml);   // control
    }

    // ───────── plan.key-lookup and plan.missing-index (lane bundle-our-own-footprint-on-the-client-s-server, rest part 1b;
    //           shape rows T3-1..T3-9, T3-11, T3-12, T3-14..T3-16, C2-03) ─────────

    private static StatementPlanFindings LookupStmt(int ordinal, string text, params string[] tables) =>
        new(ordinal, text, tables.Select(t => new LookupFinding("Key Lookup", "shop", "dbo", t)).ToList(), Array.Empty<MissingIndexGroupFinding>());

    private static StatementPlanFindings GroupStmt(int ordinal, string text, params MissingIndexGroupFinding[] groups) =>
        new(ordinal, text, Array.Empty<LookupFinding>(), groups);

    private static MissingIndexGroupFinding Group(string table, decimal? impact, params string[] columns) =>
        new(impact, "shop", "dbo", table, columns.Select(c =>
        {
            var parts = c.Split(':');
            var usage = parts[1] switch
            {
                "EQ" => SQLTriage.Data.Services.FixText.IndexColumnUsage.Equality,
                "INEQ" => SQLTriage.Data.Services.FixText.IndexColumnUsage.Inequality,
                _ => SQLTriage.Data.Services.FixText.IndexColumnUsage.Include,
            };
            return new SQLTriage.Data.Services.FixText.MissingIndexColumn(parts[0], usage);
        }).ToList());

    /// <summary>A set-B plan read whole (the reader's CursorPlanEntry), carrying the given statements' findings.</summary>
    private static CursorPlanEntry PlanB(byte[] handle, long cpu, string? obj, params StatementPlanFindings[] statements) =>
        new("shop", obj, cpu, Array.Empty<string>(), null, "CREATE PROCEDURE dbo.p AS SELECT 1", handle,
            PlanFindings.None with { StatementPlans = statements });

    private static List<(string? Object, string? Kind, string? Measure, string? Unit)> Rows(string xml) =>
        XDocument.Parse(xml).Root!.Elements("o")
            .Select(e => ((string?)e.Attribute("object"), (string?)e.Attribute("kind"), (string?)e.Attribute("measure"), (string?)e.Attribute("unit")))
            .ToList();

    /// <summary>T3-1, T3-11, T3-12, T3-16, T3-8: each statement of a whole plan that does a lookup counts once (the T-SQL's row
    /// per (plan, statement)); the column is the T-SQL's own shape: object = the handle, measure 1, no unit, handle order then
    /// statement order, total = the count.</summary>
    [Fact]
    public void Key_lookup_counts_each_statement_of_a_whole_plan_and_builds_the_TSQL_offenders_column()
    {
        var h1 = Handle(0x01); var h2 = Handle(0x02); var h3 = Handle(0x03);
        var snap = new PlanCacheSnapshot
        {
            LeftOut = 5,
            CursorPlans = new[]
            {
                PlanB(h2, 1_000_000, null, LookupStmt(0, "SELECT MAX(l.pad) FROM dbo.L l WHERE l.k > 3", "L")),
                PlanB(h1, 9_000_000, "dbo.usp_Two", LookupStmt(0, "SELECT SUM(l.v) FROM dbo.L l", "L"), LookupStmt(2, "SELECT SUM(h.v) FROM dbo.H h", "H")),
                PlanB(h3, 50_000_000, null, GroupStmt(0, "SELECT 1", Group("M", 70m, "a:EQ"))),   // no lookup: not counted
            },
        };

        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.KeyLookup, snap);

        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(3, o.Count);
        Assert.StartsWith("3 found (statement(s) with a RID or key lookup) in the 3 costliest cached plan(s): ", o.Message);
        Assert.Contains("Key Lookup on shop.dbo.L in shop.dbo.usp_Two \"SELECT SUM(l.v) FROM dbo.L l\"", o.Message);
        Assert.Contains("Key Lookup on shop.dbo.H in shop.dbo.usp_Two \"SELECT SUM(h.v) FROM dbo.H h\"", o.Message);
        Assert.EndsWith("Left out 5 monitoring/system-catalogue statement(s).", o.Message);
        Assert.Equal(3, o.PlansRead);

        var x = XDocument.Parse(o.OffendersXml!);
        Assert.Equal("3", (string?)x.Root!.Attribute("total"));
        Assert.Equal(new[] { (Hex(h1), "query-plan", "1", (string?)null), (Hex(h1), "query-plan", "1", null), (Hex(h2), "query-plan", "1", null) },
            Rows(o.OffendersXml!));
        var set = SQLTriage.Data.Services.FixText.OffenderContract.Read(o.OffendersXml);
        Assert.Equal(3, set.Total);
        Assert.All(set.Rows, r => { Assert.NotNull(r.Object); Assert.Null(r.RowError); Assert.Null(r.Error); });
        Assert.Empty(o.Subjects);
    }

    /// <summary>T3-2: no lookup in what was read is a clean pass that says what was read, with no offenders column.</summary>
    [Fact]
    public void Key_lookup_and_missing_index_clean_say_what_was_read()
    {
        var snap = new PlanCacheSnapshot
        {
            LeftOut = 4,
            CursorPlans = new[] { PlanB(Handle(0x01), 10, null), PlanB(Handle(0x02), 20, "dbo.usp_A") },
        };
        var k = PlanProbeEvaluator.Evaluate(PlanProbeKeys.KeyLookup, snap);
        Assert.Equal(PlanProbeOutcomeKind.Clean, k.Kind);
        Assert.Equal("No RID or key lookup in the 2 costliest cached plan(s). Left out 4 monitoring/system-catalogue statement(s).", k.Message);
        Assert.Null(k.OffendersXml);
        Assert.Equal(2, k.PlansRead);
        var m = PlanProbeEvaluator.Evaluate(PlanProbeKeys.MissingIndex, snap);
        Assert.Equal(PlanProbeOutcomeKind.Clean, m.Kind);
        Assert.Equal("No missing-index recommendation in the 2 costliest cached plan(s). Left out 4 monitoring/system-catalogue statement(s).", m.Message);
        Assert.Null(m.OffendersXml);
        Assert.Empty(m.Subjects);
    }

    /// <summary>
    /// T3-1, T3-8, T3-9 and C2-03: a statement's measure is its group count; rows most groups first, then handle, then
    /// statement order, unit "missing-index groups". The suggested indexes become MissingIndexSubjects (worst plan CPU first,
    /// columns in plan order, impact kept, seeks null); a group with only INCLUDE columns, or the same index again, is no
    /// new subject.
    /// </summary>
    [Fact]
    public void Missing_index_measure_is_the_group_count_most_first_and_the_groups_become_subjects()
    {
        var h1 = Handle(0x01); var h2 = Handle(0x02); var h3 = Handle(0x03); var h4 = Handle(0x04);
        var m = Group("M", 74.0426m, "a:EQ", "b:INEQ", "c:INC", "d:INC");
        var snap = new PlanCacheSnapshot
        {
            CursorPlans = new[]
            {
                PlanB(h3, 1_000, null, GroupStmt(0, "SELECT x", Group("Z", 10m, "z:INC"))),                 // INCLUDE only: no subject
                PlanB(h1, 5_000_000, null, GroupStmt(0, "SELECT SUM(m.d) FROM dbo.M m", m)),
                PlanB(h2, 9_000_000, "dbo.usp_Two", GroupStmt(1, "SELECT y", Group("X", 50m, "x:EQ"), Group("Y", 40m, "y:INEQ"))),
                PlanB(h4, 2_000, null, GroupStmt(0, "SELECT again", m)),                                    // the same index: one subject
            },
        };

        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.MissingIndex, snap);

        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(4, o.Count);
        Assert.StartsWith("4 found (statement(s) with a missing-index recommendation) in the 4 costliest cached plan(s): ", o.Message);
        Assert.Contains("2 missing-index group(s) on shop.dbo.X, shop.dbo.Y in shop.dbo.usp_Two \"SELECT y\"", o.Message);
        Assert.Equal(new[]
        {
            (Hex(h2), "query-plan", "2", "missing-index groups"), (Hex(h1), "query-plan", "1", "missing-index groups"),
            (Hex(h3), "query-plan", "1", "missing-index groups"), (Hex(h4), "query-plan", "1", "missing-index groups"),
        }, Rows(o.OffendersXml!).Take(4));
        Assert.Equal("4", (string?)XDocument.Parse(o.OffendersXml!).Root!.Attribute("total"));

        var subjects = o.Subjects.Cast<SQLTriage.Data.Services.FixText.MissingIndexSubject>().ToList();
        Assert.Equal(new[] { "X", "Y", "M" }, subjects.Select(s => s.Object));
        var ms = subjects[2];
        Assert.Equal(("shop", "dbo", 74.0426m, (long?)null), (ms.Database, ms.Schema, ms.Impact!.Value, ms.Seeks));
        Assert.Equal(new[] { "a", "b", "c", "d" }, ms.Columns.Select(c => c.Name));
        Assert.Equal(m.Columns, ms.Columns);
    }

    /// <summary>T3-14: a plan in several of the four TOP lists is one plan: two entries with one handle count once.</summary>
    [Fact]
    public void A_plan_listed_twice_in_set_B_counts_once()
    {
        var h = Handle(0x07);
        var o = PlanProbeEvaluator.Evaluate(PlanProbeKeys.KeyLookup, new PlanCacheSnapshot
        {
            CursorPlans = new[] { PlanB(h, 10, null, LookupStmt(0, "SELECT a", "L")), PlanB(h, 10, null, LookupStmt(0, "SELECT a", "L")) },
        });
        Assert.Equal(1, o.Count);
        Assert.Equal(1, o.PlansRead);
        Assert.Equal("1", (string?)XDocument.Parse(o.OffendersXml!).Root!.Attribute("total"));
    }

    /// <summary>T3-3, T3-4, T3-7 and gate row D9: a reader skip is a SKIP with no column; the key is trimmed and
    /// case-insensitive; a gap is counted in the tail; SQL Server's own objects are left out and counted.</summary>
    [Fact]
    public void Key_lookup_and_missing_index_skip_trim_count_gaps_and_leave_out_system_objects()
    {
        foreach (var key in new[] { PlanProbeKeys.KeyLookup, PlanProbeKeys.MissingIndex })
        {
            var skip = PlanProbeEvaluator.Evaluate(key, PlanCacheSnapshot.Skip("no VIEW SERVER STATE"));
            Assert.Equal(PlanProbeOutcomeKind.Skip, skip.Kind);
            Assert.Null(skip.OffendersXml);
            Assert.True(PlanProbeKeys.IsKnown("  " + key.ToUpperInvariant() + " "));
        }

        var snap = new PlanCacheSnapshot
        {
            CursorPlans = new[]
            {
                new CursorPlanEntry("msdb", "dbo.sp_sysjob", 90_000, Array.Empty<string>(), null, "x", Handle(0x09),
                    PlanFindings.None with { StatementPlans = new[] { LookupStmt(0, "SELECT j", "sysjobs") } }),
                new CursorPlanEntry("shop", null, 1, Array.Empty<string>(), "no plan in the cache for this statement", "y", Handle(0x08)),
                PlanB(Handle(0x07), 10_000, null, LookupStmt(0, "SELECT 3", "L")),
            },
        };
        var o = PlanProbeEvaluator.Evaluate(" PLAN.Key-Lookup ", snap);
        Assert.Equal(PlanProbeOutcomeKind.Offenders, o.Kind);
        Assert.Equal(1, o.Count);
        Assert.DoesNotContain("sp_sysjob", o.Message);
        Assert.Contains("Also 1 in SQL Server's own objects in master/msdb/model (not changeable, left out).", o.Message);
        Assert.EndsWith("Not assessed: 1 plan(s) no longer in the cache.", o.Message);
        Assert.Equal(1, o.Gaps);
        Assert.Equal("1", (string?)XDocument.Parse(o.OffendersXml!).Root!.Attribute("total"));
    }

    /// <summary>The column carries at most five rows (contract v1), the total counts every hit; the all-rows evaluation the
    /// live parity test reads carries every row with the same total and order.</summary>
    [Fact]
    public void The_column_is_capped_at_five_rows_and_the_all_rows_evaluation_is_not()
    {
        var plans = Enumerable.Range(1, 7).Select(i => PlanB(Handle((byte)i), i * 100, null, LookupStmt(0, "SELECT " + i, "L"))).ToArray();
        var snap = new PlanCacheSnapshot { CursorPlans = plans };
        var capped = PlanProbeEvaluator.Evaluate(PlanProbeKeys.KeyLookup, snap);
        var all = PlanProbeEvaluator.EvaluateAllRows(PlanProbeKeys.KeyLookup, snap);
        Assert.Equal(new[] { "7", "7" }, new[] { capped.OffendersXml!, all.OffendersXml! }.Select(x => (string?)XDocument.Parse(x).Root!.Attribute("total")));
        Assert.Equal(Rows(all.OffendersXml!).Take(5), Rows(capped.OffendersXml!));
        Assert.Equal(plans.Select(p => Hex(p.PlanHandle!)), Rows(all.OffendersXml!).Select(r => r.Object));
        Assert.Equal(capped.Message, all.Message);
    }

    /// <summary>T3-12 and T3-16 on a CAPTURED plan: KL-two (NEW2022) read whole is two lookup statements, so two rows with
    /// one handle, as the T-SQL counts when both statements are in its TOP lists.</summary>
    [Fact]
    public void The_captured_two_statement_batch_counts_two_lookups_and_two_groups()
    {
        var plan = PlanXmlParser.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "PlanProbe", "KL-two.sqlplan")));
        var h = Handle(0x0C);
        var snap = new PlanCacheSnapshot
        {
            CursorPlans = new[] { new CursorPlanEntry("_SQLT_TEST_footprint_1b", "dbo.kl_two", 296_913, plan.CursorTypes, null, "CREATE PROCEDURE dbo.kl_two", h, plan) },
        };
        var k = PlanProbeEvaluator.Evaluate(PlanProbeKeys.KeyLookup, snap);
        Assert.Equal(2, k.Count);
        Assert.Equal(new[] { Hex(h), Hex(h) }, Rows(k.OffendersXml!).Select(r => r.Object));
        Assert.Contains("RID Lookup on _SQLT_TEST_footprint_1b.dbo.H", k.Message);
        var m = PlanProbeEvaluator.Evaluate(PlanProbeKeys.MissingIndex, snap);
        Assert.Equal(2, m.Count);
        Assert.Equal(new[] { "L", "H" }, m.Subjects.Select(s => s.Object));
    }

    /// <summary>T3-15: the four older keys' results do not change when the set-B plans carry the new statement findings.</summary>
    [Fact]
    public void The_older_keys_are_unchanged_by_the_new_statement_findings()
    {
        PlanCacheSnapshot Snap(bool withFindings) => new()
        {
            LeftOut = 2,
            Statements = new[] { Stmt(10, Conv("shop.dbo.T.c")) },
            CursorPlans = new[]
            {
                new CursorPlanEntry("shop", "dbo.usp_A", 50, new[] { "SnapShot" }, null, "x", Handle(0x01),
                    withFindings ? PlanFindings.None with { StatementPlans = new[] { LookupStmt(0, "SELECT a", "L"), GroupStmt(1, "SELECT b", Group("M", 1m, "a:EQ")) } } : null),
            },
        };
        foreach (var key in new[] { PlanProbeKeys.ImplicitConversion, PlanProbeKeys.NonSargable, PlanProbeKeys.ScalarUdf, PlanProbeKeys.Cursor })
        {
            var before = PlanProbeEvaluator.Evaluate(key, Snap(false));
            var after = PlanProbeEvaluator.Evaluate(key, Snap(true));
            Assert.Equal((before.Kind, before.Count, before.Message, before.OffendersXml), (after.Kind, after.Count, after.Message, after.OffendersXml));
            Assert.Null(after.OffendersXml);
            Assert.Equal(before.Subjects.Count, after.Subjects.Count);
        }
    }
}
