/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data.Findings;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;
using SQLTriage.Data.Services.Licensing;
using SQLTriage.Tests.FixText;
using Xunit;

namespace SQLTriage.Tests.Findings;

/// <summary>
/// Lane framework-m1 (a finding is a row per object), item 5. The `offenders` column is parsed ONCE, OUTSIDE the
/// fix-steps gate: <see cref="CheckResult.Offenders"/> is filled in every edition (ruling R9), while fix text stays
/// gated (fix-text's I-6). The fixtures are REAL verdict rows captured from NEW2022 by the lane's corpus builder
/// (2026-10-14; C:/temp/lanes/framework-m1/builder-a/planted and parity/after8), copied here as strings.
/// </summary>
public sealed class FindingRowsTests
{
    private sealed class NotEntitled : IContentEntitlements
    {
        public bool Has(ContentKind kind) => false;
        public FullTierState State => FullTierState.FreeTier;
        public event EventHandler? Changed { add { } remove { } }
    }

    /// <summary>SQLT-BLITZ-AUTO-SHRINK on NEW2022 with the planted database m1_plant_autoshrink (AUTO_SHRINK ON): no fix_class.</summary>
    internal const string PlantedAutoShrink =
        "<offenders total=\"1\"><o db=\"m1_plant_autoshrink\" schema=\"\" object=\"\" kind=\"database\" measure=\"ON\" reason=\"AUTO_SHRINK is ON: the database shrinks its files in the background, fragmenting indexes, then regrows\"/></offenders>";

    /// <summary>SQLT-BPCHK-00790-DATABASE-OPTIONS on NEW2022, same planted database (the IF/ELSE shape): two rows, one object.</summary>
    internal const string PlantedDatabaseOptions =
        "<offenders total=\"2\"><o db=\"m1_plant_autoshrink\" schema=\"\" object=\"\" kind=\"database\" measure=\"ON\" reason=\"AUTO_CLOSE is ON: the database closes when idle and pays a cold start on the next connection\"/><o db=\"m1_plant_autoshrink\" schema=\"\" object=\"\" kind=\"database\" measure=\"ON\" reason=\"AUTO_SHRINK is ON: the database shrinks its files in the background, fragmenting indexes, then regrows\"/></offenders>";

    /// <summary>SQLT-VA-VLF-COUNT on NEW2022: v1 rows that ALSO carry fix_class log-growth.</summary>
    internal const string VlfWithFixClass =
        "<offenders total=\"2\"><o fix_class=\"log-growth\" db=\"sqlt_load_logs\" schema=\"\" object=\"\" log_file=\"sqlt_load_logs_log\" recovery=\"FULL\" reuse_wait=\"LOG_BACKUP\" vlfs=\"1048\" size_mb=\"1045.0\" growth_mb=\"1.0\" percent_growth=\"0\" kind=\"file\" measure=\"1048\" unit=\"VLFs\" reason=\"log file sqlt_load_logs_log has 1048 VLFs in 1045.0 MB\"/><o fix_class=\"log-growth\" db=\"SQLWATCH\" schema=\"\" object=\"\" log_file=\"SQLWATCH_log\" recovery=\"SIMPLE\" reuse_wait=\"NOTHING\" vlfs=\"72\" size_mb=\"2888.0\" growth_mb=\"256.0\" percent_growth=\"0\" kind=\"file\" measure=\"72\" unit=\"VLFs\" reason=\"log file SQLWATCH_log has 72 VLFs in 2888.0 MB\"/></offenders>";

    private static CheckResult Failed(string id) => new()
    {
        CheckId = id, Passed = false, ActualValue = 1, Message = "fixture", Verdict = "FAIL", InstanceName = "fixture",
    };

    private static string WriteAndRead(CheckResult r)
    {
        var store = new QuickCheckResultStore(NullLogger<QuickCheckResultStore>.Instance);
        var path = store.WriteRun("m1-rows-" + Guid.NewGuid().ToString("N"), new List<CheckResult> { r });
        Assert.NotNull(path);
        try { return File.ReadAllText(path!); }
        finally { File.Delete(path!); }
    }

    public static IEnumerable<object?[]> Editions() => new[]
    {
        new object?[] { "unentitled", new NotEntitled() },
        new object?[] { "null entitlements", null },
        new object?[] { "entitled", OffenderReaderTests.EntitledToFixSteps },
    };

    [Theory]
    [MemberData(nameof(Editions))]
    public void Planted_case_the_NEW2022_auto_shrink_row_names_the_database_in_every_edition(string edition, IContentEntitlements? e)
    {
        var r = Failed("SQLT-BLITZ-AUTO-SHRINK");
        ObjectFixProducer.ApplyOffenders(r, PlantedAutoShrink, e, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        var o = Assert.Single(r.Offenders!);
        Assert.Equal(("m1_plant_autoshrink", "", "", "database", "ON"), (o.Database, o.Schema, o.Object, o.Kind, o.Measure));
        Assert.StartsWith("AUTO_SHRINK is ON", o.Reason);
        Assert.Equal(1, r.OffendersTotal);
        Assert.Null(r.OffendersUnreadable);
        // A row without fix_class is a plain row: no fix and NO "Fix text unavailable" line, in any edition.
        Assert.Null(r.ObjectFixes);
        Assert.True(r.ObjectFixUnavailable is null, edition + ": " + string.Join(" | ", r.ObjectFixUnavailable ?? Array.Empty<string>()));
        Assert.Equal("m1_plant_autoshrink · ON · AUTO_SHRINK is ON: the database shrinks its files in the background, fragmenting indexes, then regrows", o.ToString());
    }

    [Theory]
    [MemberData(nameof(Editions))]
    public void Planted_case_the_IF_ELSE_database_options_row_keeps_both_rows(string edition, IContentEntitlements? e)
    {
        var r = Failed("SQLT-BPCHK-00790-DATABASE-OPTIONS");
        ObjectFixProducer.ApplyOffenders(r, PlantedDatabaseOptions, e, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(2, r.Offenders!.Count);
        Assert.All(r.Offenders, o => Assert.Equal(("m1_plant_autoshrink", "database"), (o.Database, o.Kind)));
        Assert.StartsWith("AUTO_CLOSE is ON", r.Offenders[0].Reason);
        Assert.Equal(2, r.OffendersTotal);
        Assert.True(r.ObjectFixUnavailable is null && r.ObjectFixes is null, edition);
    }

    [Fact]
    public void The_parse_is_outside_the_gate_and_I6_still_holds()
    {
        // Unentitled: the plain rows ARE there (parsed outside the gate) ...
        var r = Failed("SQLT-VA-VLF-COUNT");
        ObjectFixProducer.ApplyOffenders(r, VlfWithFixClass, new NotEntitled(), ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(new[] { "sqlt_load_logs", "SQLWATCH" }, r.Offenders!.Select(o => o.Database));
        Assert.Equal(("file", "1048", "VLFs"), (r.Offenders[0].Kind, r.Offenders[0].Measure, r.Offenders[0].Unit));
        Assert.Equal(2, r.OffendersTotal);
        // ... and fix-text's I-6 still holds: no fix text anywhere, the per-run JSON included.
        Assert.Null(r.ObjectFixes);
        Assert.Null(r.ObjectFixUnavailable);
        var json = WriteAndRead(r);
        Assert.Contains("\"Offenders\"", json);
        Assert.Contains("sqlt_load_logs_log has 1048 VLFs", json);
        Assert.DoesNotContain("ObjectFix", json);

        // Control: entitled, the SAME column gives the same rows AND the composed fixes, and both read back.
        var r2 = Failed("SQLT-VA-VLF-COUNT");
        ObjectFixProducer.ApplyOffenders(r2, VlfWithFixClass, OffenderReaderTests.EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(r.Offenders.Select(o => o.ToString()), r2.Offenders!.Select(o => o.ToString()));
        Assert.NotEmpty(r2.ObjectFixes!);
        var json2 = WriteAndRead(r2);
        Assert.Contains("\"ObjectFixes\"", json2);
        var payload = System.Text.Json.JsonSerializer.Deserialize<QuickCheckResultStore.RunPayload>(json2)!;
        var back = Assert.Single(payload.Results);
        Assert.Equal(r2.Offenders.Select(o => o.ToString()), back.Offenders!.Select(o => o.ToString()));
        Assert.Equal(2, back.OffendersTotal);
    }

    [Fact]
    public void A_row_missing_a_v1_attribute_is_a_row_error_and_never_the_verdict()
    {
        // fix-text's pre-v1 shape (no kind/measure/reason): the fix half still reads, the row half says why not.
        var r = Failed("SQLT-CUSTOM-HEAP-FORWARDED-RECORDS");
        ObjectFixProducer.ApplyOffenders(r,
            @"<offenders total=""1""><o fix_class=""heap-forwarding"" db=""AppDb"" schema=""dbo"" object=""H"" forwarded=""1"" pages=""2"" nc_indexes=""0""/></offenders>",
            OffenderReaderTests.EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r.Offenders);
        Assert.Equal("Offender unreadable: AppDb.dbo.H: attribute 'kind' is missing", Assert.Single(r.OffendersUnreadable!));
        Assert.Single(r.ObjectFixes!);
        Assert.False(r.Passed);
        Assert.Equal("FAIL", r.Verdict);
    }

    [Theory]
    [InlineData(@"<o db=""D"" schema="""" object="""" kind=""galaxy"" measure=""1"" reason=""r""/>", "this SQLTriage version does not know kind 'galaxy'")]
    [InlineData(@"<o db="""" schema="""" object="""" kind=""database"" measure=""1"" reason=""r""/>", "the offender has no identity: db, schema and object are all empty")]
    [InlineData(@"<o db=""D"" schema="""" object="""" kind=""database"" measure=""1"" reason="" ""/>", "the offender's reason is empty")]
    [InlineData(@"<o db=""D"" schema="""" object="""" kind=""database"" reason=""r""/>", "attribute 'measure' is missing")]
    public void An_unreadable_v1_row_says_why(string o, string why)
    {
        var read = Assert.Single(OffenderContract.Read("<offenders total=\"1\">" + o + "</offenders>").Rows);
        Assert.Null(read.Object);
        Assert.Equal(why, read.RowError);
        Assert.Null(read.Error); // no fix_class: no fix half, so no I-7 line
    }

    [Fact]
    public void The_total_is_the_true_count_and_may_exceed_the_rows()
    {
        var one = @"<o db=""D"" schema=""dbo"" object=""T"" kind=""table"" measure=""9"" reason=""r""/>";
        var set = OffenderContract.Read("<offenders total=\"117\">" + string.Concat(Enumerable.Repeat(one, 7)) + "</offenders>");
        Assert.Equal(117, set.Total);
        Assert.Equal(OffenderContract.MaxOffenders, set.Rows.Count);
        Assert.Null(set.TotalError);
        Assert.Equal("the <offenders> root has no total", OffenderContract.Read("<offenders>" + one + "</offenders>").TotalError);
    }

    [Fact]
    public void A_check_without_the_column_writes_nothing()
    {
        var r = Failed("SQLT-X");
        ObjectFixProducer.ApplyOffenders(r, (string?)null, OffenderReaderTests.EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r.Offenders);
        Assert.Null(r.OffendersTotal);
        Assert.Null(r.OffendersUnreadable);
    }
}
