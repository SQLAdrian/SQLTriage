/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Data;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services.Editions;
using SQLTriage.Data.Services.FixText;
using Xunit;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// The offender contract and the verdict-row reader, on fixture XML (lane sqltriage-fix-text-for-named-objects, brief 2.3).
/// I-7: an offender the app cannot map is a "Fix text unavailable" line, never silence, and never touches the verdict.
/// I-8: a verdict row with no <c>offenders</c> column (the held corpus, old checks) reads as no offenders.
/// </summary>
public sealed class OffenderReaderTests
{
    private sealed class Entitled : IContentEntitlements
    {
        public bool Has(ContentKind kind) => true;
        public SQLTriage.Data.Services.Licensing.FullTierState State => SQLTriage.Data.Services.Licensing.FullTierState.Available;
        public event EventHandler? Changed { add { } remove { } }
    }

    internal static readonly IContentEntitlements EntitledToFixSteps = new Entitled();

    internal const string AllSix = @"<offenders>
<o fix_class=""missing-index"" db=""AppDb"" schema=""dbo"" object=""Invoice"" impact=""87.5"" seeks=""1200"">
  <c name=""CustomerId"" usage=""EQUALITY""/><c name=""IssuedOn"" usage=""INEQUALITY""/><c name=""Total"" usage=""INCLUDE""/>
</o>
<o fix_class=""stale-statistics"" db=""AppDb"" schema=""dbo"" object=""Invoice"" stat=""st_IssuedOn"" no_recompute=""1"" rows=""250000"" mod_counter=""90000"" last_updated=""2026-09-01T10:00:00""/>
<o fix_class=""heap-forwarding"" db=""AppDb"" schema=""dbo"" object=""EventLog"" forwarded=""6665"" pages=""2267"" nc_indexes=""2""/>
<o fix_class=""log-growth"" db=""AppDb"" schema="""" object="""" log_file=""AppDb_log"" recovery=""FULL"" reuse_wait=""LOG_BACKUP"" vlfs=""1500"" size_mb=""800"" growth_mb=""10"" percent_growth=""1""/>
<o fix_class=""spill"" db=""AppDb"" schema=""dbo"" object=""usp_Report"" query=""usp_Report"" statement=""SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 10)"" spills=""42"" grant_kb=""1024"" used_kb=""1000"">
  <s db=""AppDb"" schema=""dbo"" table=""Invoice"" column=""a"" asc=""1""/>
</o>
</offenders>";

    /// <summary>Lane change-plan-2-config-fix-templates: the five instance-configuration wire forms (values as the live
    /// instances report them; max server memory staged one MB above its cap).</summary>
    internal const string ConfigFive = @"<offenders total=""5"">
<o fix_class=""max-server-memory"" db="""" schema="""" object=""max server memory (MB)"" kind=""config-option"" measure=""27126"" unit=""MB"" reason=""above the cap the host's memory gives"" value=""27126"" value_in_use=""27126"" is_advanced=""1"" show_advanced=""0"" physical_mb=""32245"" min_mb=""128""/>
<o fix_class=""optimize-for-ad-hoc"" db="""" schema="""" object=""optimize for ad hoc workloads"" kind=""config-option"" measure=""0"" reason=""off"" value=""0"" value_in_use=""0"" is_advanced=""1"" show_advanced=""1"" single_use_plans=""25"" single_use_mb=""18.4""/>
<o fix_class=""backup-checksum-default"" db="""" schema="""" object=""backup checksum default"" kind=""config-option"" measure=""0"" reason=""off"" value=""0"" value_in_use=""0"" is_advanced=""0"" show_advanced=""1"" dbs_without_checksum=""0""/>
<o fix_class=""backup-compression-default"" db="""" schema="""" object=""backup compression default"" kind=""config-option"" measure=""0"" reason=""off"" value=""0"" value_in_use=""0"" is_advanced=""0"" show_advanced=""1""/>
<o fix_class=""file-autogrowth"" db=""cp2_scratch"" schema="""" object=""cp2_scratch_log"" kind=""file"" measure=""10"" unit=""percent"" reason=""percent growth"" is_log=""1"" size_mb=""8"" percent_growth=""1"" growth_pct=""10"" ifi=""1"" is_encrypted=""0""/>
</offenders>";

    [Fact]
    public void The_config_classes_parse_to_their_subjects_and_rows()
    {
        var set = OffenderContract.Read(ConfigFive);
        Assert.Equal(5, set.Total);
        Assert.All(set.Rows, r => { Assert.Null(r.Error); Assert.Null(r.RowError); Assert.NotNull(r.Object); });
        var mem = Assert.IsType<MaxServerMemorySubject>(set.Rows[0].Subject);
        Assert.Equal(("max server memory (MB)", 27126L, 27126L, true, 0L, 32245L, 128L),
            (mem.Object, mem.Value!.Value, mem.InUse!.Value, mem.IsAdvanced!.Value, mem.ShowAdvanced!.Value, mem.PhysicalMb!.Value, mem.MinMb!.Value));
        var adhoc = Assert.IsType<OptimizeForAdHocSubject>(set.Rows[1].Subject);
        Assert.Equal((25L, 18.4m), (adhoc.SingleUsePlans!.Value, adhoc.SingleUseMb!.Value));
        Assert.Equal(0L, Assert.IsType<BackupChecksumDefaultSubject>(set.Rows[2].Subject).DatabasesWithoutChecksum);
        Assert.IsType<BackupCompressionDefaultSubject>(set.Rows[3].Subject);
        var file = Assert.IsType<FileAutogrowthSubject>(set.Rows[4].Subject);
        Assert.Equal(("cp2_scratch", "cp2_scratch_log", true, 8m, true, 10m, (decimal?)null, true, false),
            (file.Database, file.Object, file.IsLog, file.SizeMb!.Value, file.PercentGrowth!.Value, file.GrowthPct!.Value, file.GrowthMb, file.Ifi!.Value, file.Encrypted!.Value));
        // Each composes, as the live servers stand after staging (the composer gets the facts the check measured).
        foreach (var r in set.Rows)
            Assert.NotNull(ObjectFixComposer.Compose(r.Subject!, ObjectFixComposerTests.Enterprise2022RgOff).Fix);
    }

    /// <summary>Lane change-plan-2b: the two wire forms (OffenderContract doc comment; critic C9). The tempdb row carries
    /// one &lt;f&gt; per data file; the third file is listed by sys.master_files only (an empty size_mb).</summary>
    internal const string TempdbAndFp = @"<offenders total=""2"">
<o fix_class=""tempdb-files"" kind=""database"" db=""tempdb"" schema="""" object="""" measure=""3"" unit=""files"" reason=""fewer data files than logical processors"" cpu_count=""8"" ifi=""1"" is_encrypted=""0"">
<f name=""tempdev"" path=""T:\TempDB\tempdb.mdf"" size_mb=""520"" startup_mb=""8"" percent_growth=""0"" file_id=""1"" growth_mb=""512""/>
<f name=""temp2"" path=""T:\TempDB\tempdb_mssql_2.ndf"" size_mb=""520"" startup_mb=""8"" percent_growth=""1"" file_id=""3"" growth_pct=""10""/>
<f name=""temp3"" path=""T:\TempDB\tempdb_mssql_3.ndf"" size_mb="""" startup_mb=""8"" percent_growth=""0"" file_id=""4"" growth_mb=""512""/>
</o>
<o fix_class=""forced-parameterization"" kind=""database"" db=""AppDb"" schema="""" object="""" measure=""1800"" unit=""plans"" reason=""many single-use plans"" parameterization_forced=""0"" qs_state=""READ_WRITE"" qs_history_days=""21.5"" qs_covered_days=""7"" single_use_plans=""1800"" single_use_mb=""240.5""/>
</offenders>";

    [Fact]
    public void The_tempdb_and_forced_parameterization_classes_parse_to_their_subjects_and_rows()
    {
        var set = OffenderContract.Read(TempdbAndFp);
        Assert.Equal(2, set.Total);
        Assert.All(set.Rows, r => { Assert.Null(r.Error); Assert.Null(r.RowError); Assert.NotNull(r.Object); });
        var t = Assert.IsType<TempdbFilesSubject>(set.Rows[0].Subject);
        Assert.Equal(("tempdb", 8L, true, false, 3), (t.Database, t.CpuCount!.Value, t.Ifi!.Value, t.Encrypted!.Value, t.Files.Count));
        Assert.Equal(new TempdbDataFile("tempdev", @"T:\TempDB\tempdb.mdf", 1, 520m, 8m, false, 512m, null), t.Files[0]);
        Assert.Equal(new TempdbDataFile("temp2", @"T:\TempDB\tempdb_mssql_2.ndf", 3, 520m, 8m, true, null, 10m), t.Files[1]);
        Assert.Null(t.Files[2].SizeMb);
        // A file in one view only: the reader keeps it, the composer says so (R12).
        Assert.Contains("only sys.master_files lists it", ObjectFixComposer.Compose(t).Unavailable);
        var fp = Assert.IsType<ForcedParameterizationSubject>(set.Rows[1].Subject);
        Assert.Equal(new ForcedParameterizationSubject("AppDb", false, "READ_WRITE", 21.5m, 7, 1800, 240.5m), fp);
        Assert.NotNull(ObjectFixComposer.Compose(fp).Fix);
        // Every class attribute of forced-parameterization is optional; tempdb-files needs at least one <f>.
        var bare = OffenderContract.Parse(@"<offenders total=""1""><o fix_class=""forced-parameterization"" kind=""database"" db=""AppDb"" schema="""" object="""" measure=""0"" reason=""r""/></offenders>").Single();
        Assert.Equal(new ForcedParameterizationSubject("AppDb", null, null, null, null, null, null), bare.Subject);
        var noFile = OffenderContract.Parse(@"<offenders total=""1""><o fix_class=""tempdb-files"" kind=""database"" db=""tempdb"" schema="""" object="""" measure=""0"" reason=""r""/></offenders>").Single();
        Assert.Null(noFile.Subject);
        Assert.Equal("the tempdb-files offender names no data file (<f>)", noFile.Error);
    }

    [Fact]
    public void Every_contract_class_parses_to_its_subject()
    {
        var reads = OffenderContract.Parse(AllSix);
        Assert.Equal(5, reads.Count);
        Assert.All(reads, r => Assert.Null(r.Error));
        var mi = Assert.IsType<MissingIndexSubject>(reads[0].Subject);
        Assert.Equal(new[] { "CustomerId", "IssuedOn", "Total" }, mi.Columns.Select(c => c.Name));
        Assert.Equal(new[] { IndexColumnUsage.Equality, IndexColumnUsage.Inequality, IndexColumnUsage.Include }, mi.Columns.Select(c => c.Usage));
        Assert.Equal(87.5m, mi.Impact);
        var st = Assert.IsType<StaleStatisticsSubject>(reads[1].Subject);
        Assert.True(st.NoRecompute);
        Assert.Equal(90000, st.ModificationCounter);
        Assert.IsType<HeapForwardingSubject>(reads[2].Subject);
        var lg = Assert.IsType<LogGrowthSubject>(reads[3].Subject);
        Assert.Equal("AppDb_log", lg.LogFile);
        Assert.True(lg.PercentGrowth);
        Assert.Equal("the log of AppDb", reads[3].ObjectLabel);
        var sp = Assert.IsType<SpillSubject>(reads[4].Subject);
        Assert.Single(sp.SortColumns);
    }

    [Fact]
    public void Memory_grant_and_implicit_conversion_wire_forms_parse()
    {
        var reads = OffenderContract.Parse(@"<offenders>
<o fix_class=""memory-grant"" db=""AppDb"" schema="""" object="""" query=""ad hoc"" statement=""SELECT 1"" grant_kb=""512000"" used_kb=""64000"" ideal_kb=""600000"" waiting=""0"" group=""default"" group_cap_pct=""25""/>
<o fix_class=""implicit-conversion"" db=""AppDb"" schema=""dbo"" object=""Customer"" column=""AccountCode"" converted_to=""nvarchar(20)"" query=""ad hoc""/>
</offenders>");
        var mg = Assert.IsType<MemoryGrantSubject>(reads[0].Subject);
        Assert.Equal(25m, mg.GroupCapPercent);
        Assert.False(mg.Waiting);
        var ic = Assert.IsType<ImplicitConversionSubject>(reads[1].Subject);
        Assert.Null(ic.DeclaredType);
    }

    [Fact]
    public void Log_growth_percent_growth_carries_no_growth_mb_and_still_composes()
    {
        // S1b contract note (1): growth_mb is present ONLY for a fixed growth.
        var r = Assert.Single(OffenderContract.Parse(@"<offenders><o fix_class=""log-growth"" db=""AppDb"" schema="""" object="""" log_file=""AppDb_log"" recovery=""FULL"" reuse_wait=""LOG_BACKUP"" vlfs=""1100"" size_mb=""1098"" percent_growth=""1""/></offenders>"));
        var lg = Assert.IsType<LogGrowthSubject>(r.Subject);
        Assert.Null(lg.GrowthMb);
        var f = ObjectFixComposer.Compose(lg, ObjectFixComposerTests.Standard2019).Fix!;
        Assert.StartsWith("The log of [AppDb] holds 1,100 virtual log files (VLFs), and its log grows by a percentage of its size. ", f.Why);
        Assert.EndsWith("SIZE = 1536MB, FILEGROWTH = 512MB);", f.Statement);
    }

    [Fact]
    public void Memory_grant_from_the_plan_cache_has_no_group_and_offers_no_cap()
    {
        // S1b contract note (3): group and group_cap_pct only for a live waiter; never guess a cap.
        var r = Assert.Single(OffenderContract.Parse(@"<offenders><o fix_class=""memory-grant"" db=""AppDb"" schema="""" object="""" query=""ad hoc"" statement=""SELECT 1 FROM dbo.T"" grant_kb=""512000"" used_kb=""64000"" ideal_kb=""600000"" waiting=""0""/></offenders>"));
        var o = ObjectFixComposer.Compose(r.Subject!, ObjectFixComposerTests.Enterprise2022RgOff);
        Assert.Equal("Fix text unavailable for an ad hoc statement in [AppDb]: no MIN_GRANT_PERCENT hint is in the statement text, and the query's workload group and its grant cap were not read", o.Unavailable);
    }

    [Fact]
    public void At_most_five_offenders_are_read()
    {
        var one = @"<o fix_class=""heap-forwarding"" db=""AppDb"" schema=""dbo"" object=""H"" forwarded=""1"" pages=""2"" nc_indexes=""0""/>";
        Assert.Equal(OffenderContract.MaxOffenders, OffenderContract.Parse("<offenders>" + string.Concat(Enumerable.Repeat(one, 9)) + "</offenders>").Count);
    }

    [Theory]
    [InlineData(@"<offenders><o fix_class=""index-bloat"" db=""AppDb"" schema=""dbo"" object=""T""/></offenders>", "AppDb.dbo.T", "this SQLTriage version does not know fix_class 'index-bloat'")]
    [InlineData(@"<offenders><o fix_class=""heap-forwarding"" db=""AppDb"" schema=""dbo"" object=""T"" pages=""2"" nc_indexes=""0""/></offenders>", "AppDb.dbo.T", "attribute 'forwarded' is missing")]
    [InlineData(@"<offenders><o fix_class=""heap-forwarding"" db=""AppDb"" schema=""dbo"" object=""T"" forwarded=""many"" pages=""2"" nc_indexes=""0""/></offenders>", "AppDb.dbo.T", "attribute 'forwarded' is not a whole number")]
    [InlineData(@"<offenders><o fix_class=""stale-statistics"" db=""AppDb"" schema=""dbo"" object=""T"" stat=""s"" no_recompute=""yes"" rows=""1"" mod_counter=""1""/></offenders>", "AppDb.dbo.T", "attribute 'no_recompute' is not 0 or 1")]
    // framework-m1 (contract v1): an ABSENT fix_class is a plain row with no fix half (FindingRowsTests); an EMPTY one is still an error.
    [InlineData(@"<offenders><o fix_class="""" db=""AppDb"" schema=""dbo"" object=""T""/></offenders>", "AppDb.dbo.T", "the offender has no fix_class")]
    [InlineData(@"<offenders><o fix_class=""missing-index"" db=""AppDb"" schema=""dbo"" object=""T""><c name=""x"" usage=""SIDEWAYS""/></o></offenders>", "AppDb.dbo.T", "a missing-index column usage is not EQUALITY, INEQUALITY or INCLUDE")]
    [InlineData(@"<offenders><o fix_class=""heap", "this finding", null)]
    [InlineData(@"<rows><o/></rows>", "this finding", "the offenders column has no <offenders> root")]
    public void An_unmappable_offender_is_an_error_naming_the_object(string xml, string label, string? reason)
    {
        // Build round 2 (INV-AUTH): a reader's refusal is the constant rule it applied; the value the server sent ('many',
        // 'yes', 'SIDEWAYS') is log detail, so the expected reasons above never carry it. Build round 3: the attribute's
        // NAME is a literal at each reader (followed by AuthoredRefusalCensusTests), so the rule names it again.
        var r = Assert.Single(OffenderContract.Parse(xml));
        Assert.Null(r.Subject);
        Assert.Equal(label, r.ObjectLabel);
        if (reason is null) Assert.StartsWith("the offenders column is not well-formed XML (", r.Error);
        else Assert.Equal(reason, r.Error);
    }

    [Fact]
    public void A_dtd_is_refused_not_expanded()
    {
        var r = Assert.Single(OffenderContract.Parse("<!DOCTYPE offenders [<!ENTITY x \"boom\">]><offenders>&x;</offenders>"));
        Assert.Null(r.Subject);
        Assert.StartsWith("the offenders column is not well-formed XML (", r.Error);
    }

    // ───────── the verdict-row reader (CheckExecutionService) ─────────

    private static IDataReader Row(bool withOffenders, object? offenders)
    {
        var t = new DataTable();
        t.Columns.Add("result", typeof(string));
        t.Columns.Add("message", typeof(string));
        t.Columns.Add("count", typeof(int));
        if (withOffenders) t.Columns.Add("offenders", typeof(string));
        var values = withOffenders ? new object[] { "FAIL", "3 found", 3, offenders ?? DBNull.Value } : new object[] { "FAIL", "3 found", 3 };
        t.Rows.Add(values);
        var reader = t.CreateDataReader();
        Assert.True(reader.Read());
        return reader;
    }

    [Fact]
    public void I8_a_verdict_row_with_no_offenders_column_reads_as_none_and_changes_nothing()
    {
        using var reader = Row(withOffenders: false, null);
        Assert.Null(CheckExecutionService.ReadOffendersColumn(reader, NullLogger.Instance, "SQLT-X"));
        var r = Failed();
        ObjectFixProducer.ApplyOffenders(r, CheckExecutionService.ReadOffendersColumn(reader, NullLogger.Instance, "SQLT-X"),
            EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r.ObjectFixes);
        Assert.Null(r.ObjectFixUnavailable);
    }

    [Fact]
    public void A_null_offenders_value_reads_as_none()
    {
        using var reader = Row(withOffenders: true, null);
        Assert.Null(CheckExecutionService.ReadOffendersColumn(reader, NullLogger.Instance, "SQLT-X"));
    }

    [Fact]
    public void The_offenders_column_is_read_by_name_and_composed()
    {
        using var reader = Row(withOffenders: true, AllSix);
        var xml = CheckExecutionService.ReadOffendersColumn(reader, NullLogger.Instance, "SQLT-X");
        Assert.Equal(AllSix, xml);
        var r = Failed();
        ObjectFixProducer.ApplyOffenders(r, xml, EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Equal(new[] { FixClass.MissingIndex, FixClass.StaleStatistics, FixClass.HeapForwarding, FixClass.LogGrowth, FixClass.Spill },
            r.ObjectFixes!.Select(f => f.Class));
        Assert.Null(r.ObjectFixUnavailable);
    }

    private static CheckResult Failed() => new()
    {
        CheckId = "SQLT-X", Passed = false, ActualValue = 3, Message = "3 found", Verdict = "FAIL", ErrorMessage = null,
    };

    [Theory]
    [InlineData(@"<offenders><o fix_class=""index-bloat"" db=""AppDb"" schema=""dbo"" object=""T""/></offenders>",
        "Fix text unavailable for AppDb.dbo.T: this SQLTriage version does not know fix_class 'index-bloat'")]
    [InlineData(@"not xml at all <", null)]
    [InlineData(@"<offenders><o fix_class=""spill"" db=""AppDb"" schema=""dbo"" object=""p"" query=""p"" statement=""SELEC broken""/></offenders>",
        "Fix text unavailable for [AppDb].[dbo].[p]: the statement text could not be parsed to look for a MAX_GRANT_PERCENT hint")]
    public void I7_an_unmappable_offender_shows_a_line_and_never_changes_the_verdict(string xml, string? line)
    {
        var r = Failed();
        ObjectFixProducer.ApplyOffenders(r, xml, EntitledToFixSteps, ObjectFixComposerTests.Standard2019, NullLogger.Instance);
        Assert.Null(r.ObjectFixes);
        var gap = Assert.Single(r.ObjectFixUnavailable!);
        if (line is null) Assert.StartsWith("Fix text unavailable for this finding: the offenders column is not well-formed XML (", gap);
        else Assert.Equal(line, gap);
        // The verdict fields are exactly as the check set them.
        Assert.False(r.Passed);
        Assert.Equal(3, r.ActualValue);
        Assert.Equal("3 found", r.Message);
        Assert.Equal("FAIL", r.Verdict);
        Assert.Null(r.ErrorMessage);
    }
}
