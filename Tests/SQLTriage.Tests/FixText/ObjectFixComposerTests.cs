/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SQLTriage.Data.Services.FixText;
using Xunit;

namespace SQLTriage.Tests.FixText;

/// <summary>
/// Offline, exact text of every <see cref="ObjectFixComposer"/> template and branch (lane
/// sqltriage-fix-text-for-named-objects, brief 2.2). The names are test fixtures only (I-4): no product code holds them.
/// The live proof of each statement is the lane's section-5 run on NEW2022, not this class.
/// </summary>
public sealed class ObjectFixComposerTests
{
    // EngineEdition 3 = Enterprise/Developer/Evaluation; 2 = Standard. Never the edition name.
    internal static readonly ServerTraits Enterprise2022RgOff = new(16, 3, false);
    internal static readonly ServerTraits Standard2019 = new(15, 2, null);
    internal static readonly ServerTraits Standard2025RgOn = new(17, 2, true);

    private const string IndexCostOnline =
        "Building it reads and sorts the whole table and writes about the table's size to the log. "
        + "ONLINE = ON lets reads and writes continue while it builds, with short locks at the start and the end. "
        + "Every insert, update and delete on the table then maintains it. Check the table's existing indexes first: "
        + "widening one with the same leading columns costs less than adding another.";

    private const string IndexCostOffline =
        "Building it reads and sorts the whole table and writes about the table's size to the log. "
        + "This edition cannot build it online, so it blocks writes to the table until it finishes. "
        + "Every insert, update and delete on the table then maintains it. Check the table's existing indexes first: "
        + "widening one with the same leading columns costs less than adding another.";

    internal static MissingIndexSubject MissingIndexSample() => new("AppDb", "dbo", "Invoice",
        new[]
        {
            new MissingIndexColumn("CustomerId", IndexColumnUsage.Equality),
            new MissingIndexColumn("IssuedOn", IndexColumnUsage.Inequality),
            new MissingIndexColumn("Total", IndexColumnUsage.Include),
        }, 87.5m, 1200);

    internal static ImplicitConversionSubject ConversionSample(string? declared = null) => new("AppDb", "dbo", "Customer",
        "AccountCode", "nvarchar(20)", declared, "AppDb ad hoc \"SELECT Name FROM dbo.Customer WHERE AccountCode = @p\"");

    internal static SpillSubject SpillSample(string statement, params SortColumn[] sorts) =>
        new("AppDb", "dbo", "usp_Report", "usp_Report", statement, 42, 1024, 1000, sorts);

    internal static MemoryGrantSubject GrantSample(string statement, long used = 64000, bool waiting = false) =>
        new("AppDb", "", "", "ad hoc", statement, 512000, used, 600000, waiting, "default", 25m);

    internal static LogGrowthSubject LogSample(string recovery = "FULL", string reuse = "LOG_BACKUP", decimal size = 800m, string file = "AppDb_log") =>
        new("AppDb", file, recovery, reuse, 1500, size, 10m, true, null);

    internal static StaleStatisticsSubject StatsSample(bool noRecompute = true) =>
        new("AppDb", "dbo", "Invoice", "st_IssuedOn", noRecompute, 250000, 90000, "2026-09-01T10:00:00");

    internal static HeapForwardingSubject HeapSample() => new("AppDb", "dbo", "EventLog", 6665, 2267, 2);

    // Lane change-plan-2-config-fix-templates (Stage A). Values as sys.configurations reports them; 32,245 MB is the
    // physical memory measured on this box's instances (critic facts, 2026-10-16), so the cap is 27,125 MB.
    internal static MaxServerMemorySubject MaxMemorySample(long value = 2147483647, long sao = 1, long min = 0, long? physical = 32245) =>
        new("max server memory (MB)", value, value, true, sao, physical, min);

    internal static OptimizeForAdHocSubject AdHocSample(long value = 0, long sao = 1, long? singleUsePlans = 2500) =>
        new("optimize for ad hoc workloads", value, value, true, sao, singleUsePlans, singleUsePlans.HasValue ? 310.5m : null);

    internal static BackupChecksumDefaultSubject ChecksumSample(long value = 0, long? dbs = 0) =>
        new("backup checksum default", value, value, false, 1, dbs);

    internal static BackupCompressionDefaultSubject CompressionSample(long value = 0) =>
        new("backup compression default", value, value, false, 0);

    internal static FileAutogrowthSubject AutogrowthSample(bool log = false, decimal size = 800m, bool? percent = true, decimal? pct = 10m,
        decimal? mb = null, bool? ifi = true, bool? encrypted = false, string file = "AppDb_data") =>
        new("AppDb", file, log, size, percent, pct, mb, ifi, encrypted);

    // Lane change-plan-2b (2026-10-21). Data file n as SQL Server names it by default: n = 1 is tempdev (tempdb.mdf,
    // file_id 1); n >= 2 is temp<n> (tempdb_mssql_<n>.ndf, file_id n + 1, because file_id 2 is the log).
    internal static TempdbDataFile TFile(int n, decimal size = 520m, decimal? startup = null, decimal? growthMb = 512m, decimal? pct = null,
        string folder = @"T:\TempDB") =>
        new(n == 1 ? "tempdev" : "temp" + n, folder + "\\" + (n == 1 ? "tempdb.mdf" : $"tempdb_mssql_{n}.ndf"), n == 1 ? 1 : n + 1,
            size, startup ?? size, pct is not null, pct is null ? growthMb : null, pct);

    /// <summary>4 data files of 520 MB growing 512 MB on 8 logical processors: the fix adds 4 files.</summary>
    internal static TempdbFilesSubject TempdbSample(long? cpu = 8, bool? ifi = true, bool? encrypted = false, params TempdbDataFile[] files) =>
        new("tempdb", cpu, ifi, encrypted, files.Length > 0 ? files : Enumerable.Range(1, 4).Select(n => TFile(n)).ToArray());

    /// <summary>OLD2017's shape (critic C9, 2026-10-16 record): 8 data files at 520 MB that start at 8 MB.</summary>
    internal static TempdbFilesSubject TempdbOld2017Shape() =>
        TempdbSample(8, true, false, Enumerable.Range(1, 8).Select(n => TFile(n, 520m, 8m)).ToArray());

    internal static ForcedParameterizationSubject FpSample(bool? forced = false, string? state = "READ_WRITE", decimal? days = 21.5m, int? covered = 7, string db = "AppDb") =>
        new(db, forced, state, days, covered, 1800, 240.5m);

    /// <summary>One sample per subject type (the census asserts this table covers every type).</summary>
    internal static IReadOnlyList<FixSubject> Samples() => new FixSubject[]
    {
        MissingIndexSample(),
        ConversionSample(),
        SpillSample("SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 10)"),
        GrantSample("SELECT * FROM dbo.Invoice OPTION (MIN_GRANT_PERCENT = 20)"),
        LogSample(),
        StatsSample(),
        HeapSample(),
        MaxMemorySample(),
        AdHocSample(),
        ChecksumSample(),
        CompressionSample(),
        AutogrowthSample(),
        TempdbSample(),
        FpSample(),
    };

    /// <summary>One composer BRANCH: its subject, the traits that select it, and the value it captured that its rollback
    /// must name (null when the branch captures none). FixTextInvariantCensusTests widens its loop over this table
    /// (lane change-plan-1, R2/F6): every FixClass needs at least one row.</summary>
    internal sealed record Branch(string Name, FixSubject Subject, ServerTraits Traits, string? Captured);

    private static readonly SortColumn IssuedOnAsc = new("AppDb", "dbo", "Invoice", "IssuedOn", true);

    internal static IReadOnlyList<Branch> Branches() => new[]
    {
        new Branch("MissingIndex online", MissingIndexSample(), Enterprise2022RgOff, "DROP INDEX"),
        new Branch("MissingIndex offline", MissingIndexSample(), Standard2019, "DROP INDEX"),
        new Branch("ImplicitConversion", ConversionSample("varchar(20)"), Enterprise2022RgOff, null),
        new Branch("Spill hint", SpillSample("SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 10)"), Enterprise2022RgOff, null),
        new Branch("Spill index online", SpillSample("SELECT IssuedOn FROM dbo.Invoice ORDER BY IssuedOn", IssuedOnAsc), Enterprise2022RgOff, "DROP INDEX"),
        new Branch("Spill index offline", SpillSample("SELECT IssuedOn FROM dbo.Invoice ORDER BY IssuedOn", IssuedOnAsc), Standard2019, "DROP INDEX"),
        new Branch("MemoryGrant hint", GrantSample("SELECT * FROM dbo.Invoice OPTION (MIN_GRANT_PERCENT = 20)"), Enterprise2022RgOff, null),
        new Branch("MemoryGrant RG off", GrantSample("SELECT * FROM dbo.Invoice"), Enterprise2022RgOff, "REQUEST_MAX_MEMORY_GRANT_PERCENT = 25)"),
        new Branch("MemoryGrant RG on", GrantSample("SELECT * FROM dbo.Invoice"), Standard2025RgOn, "REQUEST_MAX_MEMORY_GRANT_PERCENT = 25)"),
        new Branch("MemoryGrant RG unread", GrantSample("SELECT * FROM dbo.Invoice"), new ServerTraits(16, 3, null), "REQUEST_MAX_MEMORY_GRANT_PERCENT = 25)"),
        new Branch("LogGrowth SIMPLE fixed", new LogGrowthSubject("AppDb", "AppDb_log", "SIMPLE", "NOTHING", 1500, 800m, 1m, false, null), Enterprise2022RgOff, "FILEGROWTH = 1MB"),
        new Branch("LogGrowth SIMPLE percent", new LogGrowthSubject("AppDb", "AppDb_log", "SIMPLE", "NOTHING", 1500, 800m, null, true, null), Enterprise2022RgOff, "previous percentage"),
        new Branch("LogGrowth FULL fixed KB", new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 0.5m, false, null), Enterprise2022RgOff, "FILEGROWTH = 512KB"),
        new Branch("LogGrowth FULL percent", new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, null, true, null), Enterprise2022RgOff, "previous percentage"),
        new Branch("StaleStatistics NORECOMPUTE", StatsSample(noRecompute: true), Enterprise2022RgOff, "WITH FULLSCAN, NORECOMPUTE;"),
        new Branch("StaleStatistics auto", StatsSample(noRecompute: false), Enterprise2022RgOff, null),
        new Branch("HeapForwarding online", HeapSample(), Enterprise2022RgOff, null),
        new Branch("HeapForwarding offline", HeapSample(), Standard2019, null),
        new Branch("MaxServerMemory SAO on", MaxMemorySample(), Enterprise2022RgOff, "EXEC sys.sp_configure N'max server memory (MB)', 2147483647;"),
        new Branch("MaxServerMemory SAO raised", MaxMemorySample(sao: 0), Enterprise2022RgOff, "EXEC sys.sp_configure N'max server memory (MB)', 2147483647;\nRECONFIGURE;\nEXEC sys.sp_configure N'show advanced options', 0;"),
        new Branch("OptimizeForAdHoc SAO on", AdHocSample(), Enterprise2022RgOff, "EXEC sys.sp_configure N'optimize for ad hoc workloads', 0;"),
        new Branch("OptimizeForAdHoc SAO raised", AdHocSample(sao: 0), Standard2019, "EXEC sys.sp_configure N'show advanced options', 0;"),
        new Branch("BackupChecksumDefault", ChecksumSample(), Enterprise2022RgOff, "EXEC sys.sp_configure N'backup checksum default', 0;"),
        new Branch("BackupCompressionDefault", CompressionSample(), Standard2019, "EXEC sys.sp_configure N'backup compression default', 0;"),
        new Branch("BackupCompressionDefault edition unread", CompressionSample(), ServerTraits.Unknown, "EXEC sys.sp_configure N'backup compression default', 0;"),
        new Branch("FileAutogrowth data percent", AutogrowthSample(), Enterprise2022RgOff, "FILEGROWTH = 10%"),
        new Branch("FileAutogrowth data percent unread", AutogrowthSample(pct: null), Enterprise2022RgOff, "previous percentage"),
        new Branch("FileAutogrowth data fixed small", AutogrowthSample(size: 5000m, percent: false, pct: null, mb: 1m), Standard2019, "FILEGROWTH = 1MB"),
        new Branch("FileAutogrowth log fixed KB", AutogrowthSample(log: true, percent: false, pct: null, mb: 0.5m, file: "AppDb_log"), Enterprise2022RgOff, "FILEGROWTH = 512KB"),
        // Lane change-plan-2b (R13): add+size+growth (startups differ, so every file is sized; one file grows 64 MB), growth
        // only, the OLD2017 shape (sizes only: not reversed), and the forced-parameterization baseline branch.
        new Branch("TempdbFiles add+size+growth", TempdbSample(8, true, false, TFile(1), TFile(2, 512m), TFile(3, growthMb: 64m), TFile(4)), Enterprise2022RgOff, "was 512 MB"),
        new Branch("TempdbFiles growth only", TempdbSample(4, null, null, TFile(1), TFile(2), TFile(3, pct: 10m), TFile(4)), Enterprise2022RgOff, "FILEGROWTH = 10%"),
        new Branch("TempdbFiles startup sizes", TempdbOld2017Shape(), Enterprise2022RgOff, "was 520 MB (startup 8 MB)"),
        new Branch("ForcedParameterization baseline", FpSample(), Enterprise2022RgOff, "SIMPLE"),
    };

    [Fact]
    public void The_log_rollback_names_the_growth_the_audit_read()
    {
        var mb = Ok(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, 1m, false, null), Enterprise2022RgOff);
        Assert.Equal(FixRollbackKind.Statement, mb.RollbackKind);
        Assert.Contains("-- The audit read a fixed growth of 1 MB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', FILEGROWTH = 1MB);", mb.Rollback);
        Assert.Contains("The log backup is kept, not reversed", mb.Rollback);
        Assert.Contains(mb.Preconditions, p => p.Kind == FixPreconditionKind.CapturedValueStillCurrent && p.Expected == "1 MB" && p.Name == "AppDb_log");
        Assert.Contains(mb.Preconditions, p => p.Kind == FixPreconditionKind.BackupFolderKnown);
        Assert.Contains(mb.Preconditions, p => p.Kind == FixPreconditionKind.LogBackupRecent);

        var kb = Ok(new LogGrowthSubject("AppDb", "AppDb_log", "SIMPLE", "NOTHING", 1500, 800m, 0.5m, false, null), Enterprise2022RgOff);
        Assert.Contains("FILEGROWTH = 512KB", kb.Rollback);
        Assert.Contains("fixed growth of 512 KB", kb.Rollback);
        Assert.DoesNotContain(kb.Preconditions, p => p.Kind == FixPreconditionKind.BackupFolderKnown);

        var pct = Ok(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, null, true, null), Enterprise2022RgOff);
        Assert.Contains("back to its previous percentage (not read by the audit: check sys.master_files.growth before the change)", pct.Rollback);
        Assert.Contains(pct.Preconditions, p => p.Kind == FixPreconditionKind.CapturedValueStillCurrent && p.Expected == ObjectFixComposer.AnyPercentGrowth);

        var unread = Ok(new LogGrowthSubject("AppDb", "AppDb_log", "FULL", "LOG_BACKUP", 1500, 800m, null, null, null), Enterprise2022RgOff);
        Assert.Contains("[not measured: the audit did not read the growth setting", unread.Rollback);
    }

    [Fact]
    public void The_resource_governor_rollback_restores_the_cap_and_the_state_the_audit_read()
    {
        var off = Ok(GrantSample("SELECT * FROM dbo.Invoice"), Enterprise2022RgOff);
        Assert.Equal("ALTER WORKLOAD GROUP [default] WITH (REQUEST_MAX_MEMORY_GRANT_PERCENT = 25);\nALTER RESOURCE GOVERNOR RECONFIGURE;\n"
            + "-- Resource Governor was off (is_enabled = 0) when the audit ran: turn it off again.\nALTER RESOURCE GOVERNOR DISABLE;", off.Rollback);
        Assert.Equal(FixRisk.High, off.Risk);
        var on = Ok(GrantSample("SELECT * FROM dbo.Invoice"), Standard2025RgOn);
        Assert.DoesNotContain("DISABLE", on.Rollback);
        Assert.Equal(FixRisk.Medium, on.Risk);
        var unread = Ok(GrantSample("SELECT * FROM dbo.Invoice"), new ServerTraits(16, 3, null));
        Assert.Contains("[not measured: the audit did not read is_enabled", unread.Rollback);
        Assert.Equal("", unread.Database);
        Assert.Contains(unread.Preconditions, p => p.Kind == FixPreconditionKind.CapturedValueStillCurrent && p.Expected == "25%" && p.Name == "default");
    }

    [Fact]
    public void Index_rollbacks_come_from_the_builder_and_online_needs_the_edition()
    {
        var online = Ok(MissingIndexSample(), Enterprise2022RgOff);
        var built = SQLTriage.Data.Services.IndexDdl.FormatCreateIndex(new SQLTriage.Data.Services.IndexTarget("AppDb", "dbo", "Invoice"),
            new[] { "CustomerId", "IssuedOn" }, new[] { "Total" }, online: true);
        Assert.Equal(built.Script!.Rollback, online.Rollback);
        Assert.Equal(FixDisruption.OnlineEditionLimited, online.Disruption);
        Assert.Contains(online.Preconditions, p => p.Kind == FixPreconditionKind.EditionOffersOnline);
        var offline = Ok(MissingIndexSample(), Standard2019);
        Assert.Equal(FixDisruption.QuietPeriod, offline.Disruption);
        Assert.DoesNotContain(offline.Preconditions, p => p.Kind == FixPreconditionKind.EditionOffersOnline);
        var heap = Ok(HeapSample(), Standard2019);
        Assert.Equal(SQLTriage.Data.Services.IndexDdlGuardrails.FormatRollback(SQLTriage.Data.Services.IndexDdlOperation.Rebuild), heap.Rollback);
        Assert.Equal(FixDisruption.Offline, heap.Disruption);
        var stats = Ok(StatsSample(noRecompute: true), Enterprise2022RgOff);
        Assert.Equal(FixRollbackKind.NotReversible, stats.RollbackKind);
        Assert.Contains("UPDATE STATISTICS [AppDb].[dbo].[Invoice] ([st_IssuedOn]) WITH FULLSCAN, NORECOMPUTE;", stats.Rollback);
    }

    /// <summary>F18: the vlf_count alert composes a LogGrowthSubject of nulls (AlertSubjectResolver.VlfAdvice). Composing
    /// it gives the I-7 sentence, never a throw; the summary still reads.</summary>
    [Fact]
    public void A_log_subject_of_nulls_composes_to_an_unavailable_sentence_not_a_throw()
    {
        var s = new LogGrowthSubject("AppDb", null, null, null, 120, null, null, null, null);
        var o = ObjectFixComposer.Compose(s, ServerTraits.Unknown);
        Assert.Null(o.Fix);
        Assert.StartsWith("Fix text unavailable for the log of [AppDb]:", o.Unavailable);
        Assert.False(string.IsNullOrWhiteSpace(ObjectFixComposer.Summarize(s)));
    }

    private static ObjectFix Ok(FixSubject s, ServerTraits t)
    {
        var o = ObjectFixComposer.Compose(s, t);
        Assert.True(o.Fix != null, "expected a fix, got: " + o.Unavailable);
        Assert.Null(o.Unavailable);
        return o.Fix!;
    }

    private static string Gap(FixSubject s, ServerTraits t)
    {
        var o = ObjectFixComposer.Compose(s, t);
        Assert.Null(o.Fix);
        return o.Unavailable!;
    }

    // ───────── missing index ─────────

    [Fact]
    public void Missing_index_online_edition()
    {
        var f = Ok(MissingIndexSample(), Enterprise2022RgOff);
        Assert.Equal(FixClass.MissingIndex, f.Class);
        Assert.Equal(FixKind.Sql, f.Kind);
        Assert.Equal("[AppDb].[dbo].[Invoice]", f.Target);
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Invoice_CustomerId_IssuedOn_873242] ON [AppDb].[dbo].[Invoice] ([CustomerId], [IssuedOn]) INCLUDE ([Total]) WITH (ONLINE = ON);", f.Statement);
        Assert.Equal("Lets the queries that filter [AppDb].[dbo].[Invoice] on [CustomerId], [IssuedOn] seek the table instead of scanning it. "
            + "Queries asked for it 1,200 times, and SQL Server's improvement measure for it is 87.5.", f.Why);
        Assert.Equal("Add the missing index on [AppDb].[dbo].[Invoice] keyed on [CustomerId], [IssuedOn].", f.Summary);
        Assert.Equal(IndexCostOnline, f.Cost);
    }

    [Fact]
    public void Missing_index_offline_edition_asks_for_no_online()
    {
        var f = Ok(MissingIndexSample(), Standard2019);
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Invoice_CustomerId_IssuedOn_873242] ON [AppDb].[dbo].[Invoice] ([CustomerId], [IssuedOn]) INCLUDE ([Total]);", f.Statement);
        Assert.Equal(IndexCostOffline, f.Cost);
    }

    [Fact]
    public void Missing_index_with_no_key_column_is_unavailable()
    {
        var s = new MissingIndexSubject("AppDb", "dbo", "Invoice", new[] { new MissingIndexColumn("Total", IndexColumnUsage.Include) }, null, null);
        Assert.Equal("Fix text unavailable for [AppDb].[dbo].[Invoice]: The column list could not be read for this suggestion, so no CREATE INDEX script is offered.",
            Gap(s, Standard2019));
    }

    // ───────── implicit conversion ─────────

    [Fact]
    public void Implicit_conversion_declared_type_not_read()
    {
        var f = Ok(ConversionSample(), Standard2019);
        Assert.Equal(FixKind.Instruction, f.Kind);
        Assert.Equal("[AppDb].[dbo].[Customer].[AccountCode]", f.Target);
        Assert.Equal("The query compares [AppDb].[dbo].[Customer].[AccountCode] as nvarchar(20), so SQL Server converts the column on every row and cannot seek its index.", f.Why);
        Assert.Equal("In AppDb ad hoc \"SELECT Name FROM dbo.Customer WHERE AccountCode = @p\", declare the value compared with [AccountCode] with the column's own type instead of nvarchar(20), so the comparison can seek. "
            + "If the application cannot change, the alternative is to change the type of column [AccountCode] in [AppDb].[dbo].[Customer] to the query's type, keeping its NULL or NOT NULL setting.", f.Statement);
        Assert.Equal("Pass the value compared with [AppDb].[dbo].[Customer].[AccountCode] as the column's own type.", f.Summary);
        Assert.Equal("Changing the parameter's type costs nothing on the server. Changing the column instead rewrites every row of [AppDb].[dbo].[Customer] "
            + "and holds a schema-modification lock that blocks all access until it finishes. Each index that uses the column must be dropped before the change and rebuilt after it.", f.Cost);
    }

    [Fact]
    public void Implicit_conversion_declared_type_known()
    {
        var f = Ok(ConversionSample("varchar(20)"), Standard2019);
        Assert.Equal("In AppDb ad hoc \"SELECT Name FROM dbo.Customer WHERE AccountCode = @p\", declare the value compared with [AccountCode] as varchar(20), the column's own type, so the comparison can seek. "
            + "If the application cannot change, the alternative is to change the type of column [AccountCode] in [AppDb].[dbo].[Customer] to nvarchar(20), keeping its NULL or NOT NULL setting.", f.Statement);
    }

    // ───────── spill ─────────

    [Fact]
    public void Spill_hint_found_is_an_instruction_to_remove_it()
    {
        var f = Ok(SpillSample("SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 10)"), Standard2019);
        Assert.Equal(FixKind.Instruction, f.Kind);
        Assert.Equal("[AppDb].[dbo].[usp_Report]", f.Target);
        Assert.Equal("A MAX_GRANT_PERCENT = 10 hint caps this query's memory grant, so its sort or hash runs out of memory and spills to tempdb. It spilled 42 times.", f.Why);
        Assert.Equal("Remove OPTION (MAX_GRANT_PERCENT = 10) from the statement \"SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PE...\" in [AppDb].[dbo].[usp_Report], "
            + "or raise the value, so the query can take the memory it needs.", f.Statement);
        Assert.Equal("Stop [AppDb].[dbo].[usp_Report] spilling to tempdb: remove its MAX_GRANT_PERCENT hint, or index the columns it sorts by.", f.Summary);
        Assert.Equal("Removing the hint costs nothing to deploy. The query can then take a larger grant, and other queries wait for that memory when it is short. "
            + "On an instance with little query memory it can still spill: then index the columns it sorts by.", f.Cost);
    }

    [Fact]
    public void Spill_hint_value_may_be_a_decimal()
    {
        var f = Ok(SpillSample("SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 2.5)"), Standard2019);
        Assert.StartsWith("Remove OPTION (MAX_GRANT_PERCENT = 2.5) from ", f.Statement);
    }

    [Fact]
    public void Spill_no_hint_one_table_is_an_index_in_sort_order()
    {
        var f = Ok(SpillSample("SELECT a, b FROM dbo.Invoice ORDER BY IssuedOn, CustomerId",
            new SortColumn("AppDb", "dbo", "Invoice", "IssuedOn", true), new SortColumn("AppDb", "dbo", "Invoice", "CustomerId", true)), Standard2019);
        Assert.Equal(FixKind.Sql, f.Kind);
        Assert.Equal("[AppDb].[dbo].[Invoice]", f.Target);
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX_Invoice_IssuedOn_CustomerId_26247D] ON [AppDb].[dbo].[Invoice] ([IssuedOn], [CustomerId]);", f.Statement);
        Assert.Equal("No MAX_GRANT_PERCENT hint is in the statement text. An index in the order [AppDb].[dbo].[usp_Report] sorts by ([IssuedOn], [CustomerId]) "
            + "hands it the rows already sorted, so the optimizer can skip the sort that spills. It spilled 42 times.", f.Why);
        Assert.Equal(IndexCostOffline, f.Cost);
    }

    [Fact]
    public void Spill_neither_branch_is_unavailable_with_its_reason()
    {
        Assert.Equal("Fix text unavailable for [AppDb].[dbo].[usp_Report]: no MAX_GRANT_PERCENT hint is in the statement text, and the plan's sort columns do not all belong to one table",
            Gap(SpillSample("SELECT a FROM dbo.A JOIN dbo.B ON A.k = B.k ORDER BY A.x, B.y",
                new SortColumn("AppDb", "dbo", "A", "x", true), new SortColumn("AppDb", "dbo", "B", "y", true)), Standard2019));
        Assert.Equal("Fix text unavailable for [AppDb].[dbo].[usp_Report]: no MAX_GRANT_PERCENT hint is in the statement text, and the plan's sort columns were not read",
            Gap(SpillSample("SELECT a FROM dbo.A ORDER BY a"), Standard2019));
        Assert.Equal("Fix text unavailable for [AppDb].[dbo].[usp_Report]: the statement text could not be parsed to look for a MAX_GRANT_PERCENT hint",
            Gap(SpillSample("SELEC a FROM"), Standard2019));
    }

    [Fact]
    public void Spill_ad_hoc_names_the_database()
    {
        var s = new SpillSubject("AppDb", "", "", "ad hoc", "SELECT a FROM dbo.Invoice ORDER BY a OPTION (MAX_GRANT_PERCENT = 10)", null, null, null, Array.Empty<SortColumn>());
        Assert.Equal("an ad hoc statement in [AppDb]", Ok(s, Standard2019).Target);
    }

    // ───────── memory grant ─────────

    [Fact]
    public void Memory_grant_hint_found_is_an_instruction_to_remove_it()
    {
        var f = Ok(GrantSample("SELECT * FROM dbo.Invoice OPTION (MIN_GRANT_PERCENT = 20)"), Enterprise2022RgOff);
        Assert.Equal(FixKind.Instruction, f.Kind);
        Assert.Equal("an ad hoc statement in [AppDb]", f.Target);
        Assert.Equal("An ad hoc statement in [AppDb] is the largest unused grant in the plan cache (64,000 KB used of a 512,000 KB grant). "
            + "Its MIN_GRANT_PERCENT = 20 hint makes SQL Server reserve at least that share of memory for it, used or not.", f.Why);
        Assert.Equal("Remove OPTION (MIN_GRANT_PERCENT = 20) from the statement \"SELECT * FROM dbo.Invoice OPTION (MIN_GRANT_PERCENT = 20)\" in an ad hoc statement in [AppDb] "
            + "so it asks only for the memory it uses.", f.Statement);
        Assert.Equal("Cut the memory an ad hoc statement in [AppDb] reserves and does not use: remove its MIN_GRANT_PERCENT hint, or lower its workload group's grant cap.", f.Summary);
        Assert.Equal("Removing the hint costs nothing to deploy. The query then gets the grant the optimizer estimates, which can be smaller than the floor it had. "
            + "If that estimate is too low the query spills to tempdb instead, so check its spills after the change.", f.Cost);
    }

    [Fact]
    public void Memory_grant_no_hint_resource_governor_offered_and_off()
    {
        var f = Ok(GrantSample("SELECT * FROM dbo.Invoice ORDER BY 1"), Enterprise2022RgOff);
        Assert.Equal(FixKind.Sql, f.Kind);
        Assert.Equal("workload group [default]", f.Target);
        Assert.Equal("ALTER WORKLOAD GROUP [default] WITH (REQUEST_MAX_MEMORY_GRANT_PERCENT = 5);\nALTER RESOURCE GOVERNOR RECONFIGURE;", f.Statement);
        Assert.Equal("An ad hoc statement in [AppDb] is the largest unused grant in the plan cache (64,000 KB used of a 512,000 KB grant). "
            + "No MIN_GRANT_PERCENT hint is in the statement text, so the cap of its workload group [default] decides how much memory it can reserve.", f.Why);
        Assert.Equal("Resource Governor is off on this instance (is_enabled = 0): RECONFIGURE turns it ON for the whole instance, and a later DISABLE resets every pool and group to defaults. "
            + "The cap applies to every query in [default]. A grant hint is a percent of this cap, so a lower cap also lowers any hinted floor. "
            + "The new cap is the current 25% times the share of its grant the query used, rounded up, and never below 5%.", f.Cost);
    }

    [Fact]
    public void Memory_grant_resource_governor_state_unknown_and_on()
    {
        var unknown = Ok(GrantSample("SELECT 1 FROM dbo.Invoice"), new ServerTraits(16, 8, null));
        Assert.StartsWith("When Resource Governor is off (is_enabled = 0), RECONFIGURE turns it ON for the whole instance, and a later DISABLE resets every pool and group to defaults. ", unknown.Cost);
        var on = Ok(GrantSample("SELECT 1 FROM dbo.Invoice"), Standard2025RgOn);
        Assert.StartsWith("Resource Governor is on, so RECONFIGURE applies the new cap at once. ", on.Cost);
    }

    [Fact]
    public void Memory_grant_value_rule()
    {
        Assert.Equal(5, ObjectFixComposer.GrantCap(25m, 512000, 64000));     // 3.125 -> 4 -> floor 5
        Assert.Equal(13, ObjectFixComposer.GrantCap(25m, 1000, 500));        // 12.5 -> 13
        Assert.Null(ObjectFixComposer.GrantCap(25m, 0, 0));
    }

    [Fact]
    public void Memory_grant_unavailable_branches()
    {
        Assert.Equal("Fix text unavailable for an ad hoc statement in [AppDb]: no MIN_GRANT_PERCENT hint is in the statement text, and this server's edition does not offer Resource Governor",
            Gap(GrantSample("SELECT 1 FROM dbo.Invoice"), Standard2019));
        Assert.Equal("Fix text unavailable for an ad hoc statement in [AppDb]: it used 500,000 KB of a 512,000 KB grant, so a cap below 25% would starve it",
            Gap(GrantSample("SELECT 1 FROM dbo.Invoice", used: 500000), Enterprise2022RgOff));
        Assert.Equal("Fix text unavailable for an ad hoc statement in [AppDb]: the statement text could not be parsed to look for a MIN_GRANT_PERCENT hint",
            Gap(GrantSample("SELEC 1 FROM"), Enterprise2022RgOff));
    }

    [Fact]
    public void Memory_grant_live_waiter_with_no_grant_yet()
    {
        // S1b live run: a waiter's used_kb (and grant_kb) are NULL, so absent from the XML.
        var waiter = new MemoryGrantSubject("AppDb", "", "", "ad hoc", "SELECT 1 FROM dbo.Invoice", null, null, 600000, true, "default", 25m);
        Assert.Equal("Fix text unavailable for an ad hoc statement in [AppDb]: no MIN_GRANT_PERCENT hint is in the statement text, and it is still waiting for its grant, so the memory it would use is not known and no cap is computed",
            Gap(waiter, Enterprise2022RgOff));
        var hinted = waiter with { StatementText = "SELECT 1 FROM dbo.Invoice OPTION (MIN_GRANT_PERCENT = 100)" };
        var f = Ok(hinted, Enterprise2022RgOff);
        Assert.Equal("An ad hoc statement in [AppDb] is a query waiting for a memory grant now. Its MIN_GRANT_PERCENT = 100 hint makes SQL Server reserve at least that share of memory for it, used or not.", f.Why);
    }

    [Fact]
    public void Memory_grant_live_waiter_is_named_as_one()
    {
        var f = Ok(GrantSample("SELECT 1 FROM dbo.Invoice", waiting: true), Enterprise2022RgOff);
        Assert.Contains("is a query waiting for a memory grant now", f.Why);
        Assert.DoesNotContain("largest unused grant", f.Why);
    }

    // ───────── log growth ─────────

    [Fact]
    public void Log_growth_full_recovery()
    {
        var f = Ok(LogSample(), Standard2019);
        Assert.Equal(FixKind.Sql, f.Kind);
        Assert.Equal("[AppDb] log file [AppDb_log]", f.Target);
        Assert.Equal("BACKUP LOG [AppDb] TO DISK = N'<backup_path>';\n"
            + "EXEC [AppDb].sys.sp_executesql N'DBCC SHRINKFILE (N''AppDb_log'', 1);';\n"
            + "ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', SIZE = 832MB, FILEGROWTH = 64MB);", f.Statement);
        Assert.Equal("The log of [AppDb] holds 1,500 virtual log files (VLFs), and its log grows by 10% at a time. "
            + "Many small VLFs slow startup, restores and log backups; a shrink and one regrow leave a few large ones.", f.Why);
        Assert.Equal("In a quiet window, back up the log of [AppDb], shrink its log file [AppDb_log], then regrow it to a fixed size with a fixed autogrowth in MB.", f.Summary);
        Assert.Equal("The log backup reads the active log and needs room for it at <backup_path>. Keep that file with your other log backups: it joins the log backup chain, and a point-in-time restore needs it. Switching to SIMPLE recovery instead skips the backup and breaks the log backup chain until the next full backup. "
            + "The shrink writes no zeros. The regrow to 832 MB zero-fills the new space and holds up writes to [AppDb] while it does, except growths of 64 MB or less on SQL Server 2022 and later, which use instant file initialization. "
            + "Growth is set to a fixed 64 MB, never a percent: on SQL Server 2022 and later a growth of 64 MB or less adds 1 VLF, up to 1 GB adds 8, and larger adds 16. "
            + "If the shrink cannot free the end of the log, run it again after the next log backup.", f.Cost);
    }

    [Fact]
    public void Log_growth_simple_recovery_has_no_backup_and_a_large_log_grows_512()
    {
        var f = Ok(LogSample(recovery: "SIMPLE", reuse: "NOTHING", size: 5000m), Standard2019);
        Assert.Equal("EXEC [AppDb].sys.sp_executesql N'DBCC SHRINKFILE (N''AppDb_log'', 1);';\n"
            + "ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_log', SIZE = 5120MB, FILEGROWTH = 512MB);", f.Statement);
        Assert.StartsWith("The shrink writes no zeros.", f.Cost);
        Assert.Equal("In a quiet window, shrink the log file [AppDb_log] of [AppDb], then regrow it to a fixed size with a fixed autogrowth in MB.", f.Summary);
    }

    [Fact]
    public void Log_growth_quote_in_the_file_name_is_doubled_per_literal_level()
    {
        var f = Ok(LogSample(file: "App'log"), Standard2019);
        Assert.Contains("N'DBCC SHRINKFILE (N''App''''log'', 1);'", f.Statement);
        Assert.Contains("NAME = N'App''log'", f.Statement);
    }

    [Fact]
    public void Log_growth_unavailable_while_the_log_cannot_shrink()
    {
        Assert.Equal("Fix text unavailable for the log of [AppDb]: log_reuse_wait_desc is ACTIVE_TRANSACTION, so the log cannot shrink until that clears",
            Gap(LogSample(reuse: "ACTIVE_TRANSACTION"), Standard2019));
    }

    [Fact]
    public void Log_growth_summary_for_an_alert_needs_only_the_database()
    {
        Assert.Equal("In a quiet window, back up the log of [AppDb] first if it uses FULL or BULK_LOGGED recovery, then shrink its log file and regrow it to a fixed size with a fixed autogrowth in MB.",
            ObjectFixComposer.Summarize(new LogGrowthSubject("AppDb", null, null, null, 1500, null, null, null, null)));
    }

    // ───────── stale statistics ─────────

    [Fact]
    public void Stale_statistics_with_norecompute()
    {
        var f = Ok(StatsSample(), Standard2019);
        Assert.Equal(FixKind.Sql, f.Kind);
        Assert.Equal("[AppDb].[dbo].[Invoice] statistic [st_IssuedOn]", f.Target);
        Assert.Equal("UPDATE STATISTICS [AppDb].[dbo].[Invoice] ([st_IssuedOn]) WITH FULLSCAN;", f.Statement);
        Assert.Equal("Statistic [st_IssuedOn] on [AppDb].[dbo].[Invoice] has seen 90,000 row changes since it was last updated (2026-09-01T10:00:00), "
            + "so the optimizer plans from old row counts. It is set to NORECOMPUTE, so SQL Server never updates it on its own.", f.Why);
        Assert.Equal("Update statistic [st_IssuedOn] on [AppDb].[dbo].[Invoice] with a full scan.", f.Summary);
        Assert.Equal("It reads all 250,000 rows of [AppDb].[dbo].[Invoice], so it runs about as long as a full scan of the table. Plans that use the statistic recompile on their next run. "
            + "The statement does not repeat NORECOMPUTE, so it also turns automatic updates back on for this statistic.", f.Cost);
    }

    [Fact]
    public void Stale_statistics_without_norecompute_says_nothing_about_it()
    {
        var f = Ok(StatsSample(noRecompute: false), Standard2019);
        Assert.DoesNotContain("NORECOMPUTE", f.Why + f.Cost);
    }

    // ───────── heap forwarding ─────────

    [Fact]
    public void Heap_forwarding_offline_and_online()
    {
        var off = Ok(HeapSample(), Standard2019);
        Assert.Equal(FixKind.Sql, off.Kind);
        Assert.Equal("[AppDb].[dbo].[EventLog]", off.Target);
        Assert.Equal("ALTER TABLE [AppDb].[dbo].[EventLog] REBUILD;", off.Statement);
        Assert.Equal("[AppDb].[dbo].[EventLog] is a heap with 6,665 forwarded records: a scan reads an extra page for each one. A rebuild puts every row back in place.", off.Why);
        Assert.Equal("Rebuild heap [AppDb].[dbo].[EventLog] to remove its forwarded records.", off.Summary);
        Assert.Equal("It rewrites the whole table (2,267 pages), writes about that much to the log, and rebuilds all 2 of its nonclustered indexes. "
            + "This edition cannot rebuild online, so it holds a schema-modification lock that blocks all access until it finishes. "
            + "Forwarding comes back if updates keep growing variable-length rows. The lasting fix is a clustered index on a key the DBA chooses.", off.Cost);
        var on = Ok(HeapSample(), Enterprise2022RgOff);
        Assert.Equal("ALTER TABLE [AppDb].[dbo].[EventLog] REBUILD WITH (ONLINE = ON);", on.Statement);
        Assert.Contains("ONLINE = ON lets reads and writes continue, with short locks at the start and the end. ", on.Cost);
    }

    // ───────── rules over every template ─────────

    private sealed record UnknownSubject() : FixSubject("AppDb", "dbo", "T")
    {
        public override FixClass Class => FixClass.HeapForwarding;
    }

    [Fact]
    public void A_subject_with_no_template_is_unavailable_and_never_throws()
    {
        Assert.Equal("Fix text unavailable for [AppDb].[dbo].[T]: this SQLTriage version has no fix template for UnknownSubject",
            Gap(new UnknownSubject(), Standard2019));
    }

    [Fact]
    public void Edition_rules_key_on_engine_edition_never_the_name()
    {
        Assert.True(new ServerTraits(16, 3, null).OffersOnline);
        Assert.True(new ServerTraits(16, 8, null).OffersOnline);
        Assert.False(new ServerTraits(17, 2, null).OffersOnline);
        Assert.True(new ServerTraits(17, 2, null).OffersResourceGovernor);
        Assert.False(new ServerTraits(16, 2, null).OffersResourceGovernor);
        Assert.False(new ServerTraits(16, 4, null).OffersResourceGovernor);
        Assert.False(ServerTraits.Unknown.OffersOnline);
    }

    private static readonly string[] Banned =
    {
        "comprehensive", "robust", "seamless", "holistic", "cutting-edge", "state-of-the-art", "battle-tested", "innovative",
        "leverage", "utilize", "utilise", "facilitate", "delve", "unpack", "embark", "journey", "ecosystem", "empower",
        "foster", "orchestrate", "crucial", "vital", "paramount", "ensure", "revolutionary", "game-changing", "paradigm",
    };

    // ───────── instance configuration (lane change-plan-2-config-fix-templates, Stage A) ─────────

    [Fact]
    public void The_max_memory_formula_is_the_moved_one_unchanged()
    {
        // The numbers RemediationPrefillSeedingTests pins through RemediationRecommendedValues (full profile), here
        // through the community-compiled home both callers now share (R2).
        Assert.Equal(27125, SQLTriage.Data.ServerSizing.MaxServerMemoryMb(32245));
        Assert.Equal(3072, SQLTriage.Data.ServerSizing.MaxServerMemoryMb(4096));
        Assert.Null(SQLTriage.Data.ServerSizing.MaxServerMemoryMb(4095));
        Assert.Null(SQLTriage.Data.ServerSizing.MaxServerMemoryMb(null));
        Assert.Equal(12288, SQLTriage.Data.ServerSizing.MaxServerMemoryMb(16384));
    }

    [Fact]
    public void Max_server_memory_lowers_to_the_formula_and_restores_the_configured_value()
    {
        var f = Ok(MaxMemorySample(), Enterprise2022RgOff);
        Assert.Equal(FixClass.MaxServerMemory, f.Class);
        Assert.Equal("server option 'max server memory (MB)'", f.Target);
        Assert.Equal("EXEC sys.sp_configure N'max server memory (MB)', 27125;\nRECONFIGURE;", f.Statement);
        Assert.Equal("-- The audit read 'max server memory (MB)' = 2147483647 (configured value).\n"
            + "EXEC sys.sp_configure N'max server memory (MB)', 2147483647;\nRECONFIGURE;", f.Rollback);
        Assert.Equal((FixRisk.Medium, FixDisruption.Online, FixRollbackKind.Statement, ""), (f.Risk, f.Disruption, f.RollbackKind, f.Database));
        var pre = Assert.Single(f.Preconditions);
        Assert.Equal((FixPreconditionKind.CapturedValueStillCurrent, "", "max server memory (MB)", "2147483647"), (pre.Kind, pre.Database, pre.Name, pre.Expected));
        Assert.Equal("Confirm sys.configurations shows value_in_use = 27125 for 'max server memory (MB)'.", f.Verify);
        Assert.Contains("A cap of 27,125 MB leaves the operating system 5,120 MB.", f.Why);
        Assert.Contains("a shared host needs a smaller cap", f.Cost);
        Assert.Equal("Lower 'max server memory (MB)' to 27,125 MB so the operating system keeps the memory it needs.", f.Summary);
    }

    [Fact]
    public void An_advanced_option_raises_show_advanced_options_first_and_restores_it_last()
    {
        var f = Ok(MaxMemorySample(sao: 0), Enterprise2022RgOff);
        Assert.Equal("EXEC sys.sp_configure N'show advanced options', 1;\nRECONFIGURE;\n"
            + "EXEC sys.sp_configure N'max server memory (MB)', 27125;\nRECONFIGURE;\n"
            + "EXEC sys.sp_configure N'show advanced options', 0;\nRECONFIGURE;", f.Statement);
        Assert.Equal("-- The audit read 'max server memory (MB)' = 2147483647 (configured value).\n"
            + "EXEC sys.sp_configure N'show advanced options', 1;\nRECONFIGURE;\n"
            + "EXEC sys.sp_configure N'max server memory (MB)', 2147483647;\nRECONFIGURE;\n"
            + "EXEC sys.sp_configure N'show advanced options', 0;\nRECONFIGURE;", f.Rollback);
        Assert.Equal(new[] { ("max server memory (MB)", "2147483647"), ("show advanced options", "0") },
            f.Preconditions.Select(p => (p.Name!, p.Expected)).ToArray());
        Assert.Equal("Confirm sys.configurations shows value_in_use = 27125 for 'max server memory (MB)', and value_in_use = 0 for 'show advanced options'.", f.Verify);
        // A non-advanced option never touches show advanced options, whatever it reads.
        var c = Ok(CompressionSample(), Standard2019);
        Assert.DoesNotContain("show advanced options", c.Statement + c.Rollback);
    }

    [Fact]
    public void Max_server_memory_is_unavailable_when_nothing_would_change_or_a_fact_is_missing()
    {
        Assert.Equal("Fix text unavailable for 'max server memory (MB)': it is 1,800 MB, at or below the 27,125 MB this host's 32,245 MB of memory gives",
            Gap(MaxMemorySample(value: 1800), Enterprise2022RgOff));
        Assert.Equal("Fix text unavailable for 'max server memory (MB)': it is 27,125 MB, at or below the 27,125 MB this host's 32,245 MB of memory gives",
            Gap(MaxMemorySample(value: 27125), Enterprise2022RgOff));
        Assert.Contains("min server memory is 28,000 MB, above the 27,125 MB cap", Gap(MaxMemorySample(min: 28000), Enterprise2022RgOff));
        Assert.Contains("under the 4,096 MB", Gap(MaxMemorySample(physical: 2048), Enterprise2022RgOff));
        Assert.Contains("physical memory was not read", Gap(MaxMemorySample(physical: null), Enterprise2022RgOff));
        Assert.Contains("has a change waiting for RECONFIGURE (value 4096, value_in_use 2147483647)",
            Gap(new MaxServerMemorySubject("max server memory (MB)", 4096, 2147483647, true, 1, 32245, 0), Enterprise2022RgOff));
        Assert.Contains("'show advanced options' was not read",
            Gap(new MaxServerMemorySubject("max server memory (MB)", 2147483647, 2147483647, true, null, 32245, 0), Enterprise2022RgOff));
    }

    [Fact]
    public void Optimize_for_ad_hoc_turns_on_and_names_the_single_use_plans()
    {
        var f = Ok(AdHocSample(), Enterprise2022RgOff);
        Assert.Equal("EXEC sys.sp_configure N'optimize for ad hoc workloads', 1;\nRECONFIGURE;", f.Statement);
        Assert.Equal((FixRisk.Low, FixDisruption.Online), (f.Risk, f.Disruption));
        Assert.StartsWith("2,500 single-use ad hoc plans hold 310.5 MB of the plan cache.", f.Why);
        Assert.StartsWith("Plans already in the cache are not removed", f.Cost);
        Assert.Equal("Fix text unavailable for 'optimize for ad hoc workloads': it is already 1", Gap(AdHocSample(value: 1), Enterprise2022RgOff));
        Assert.Equal("Fix text unavailable for 'optimize for ad hoc workloads': single-use ad hoc plan-cache counts were not read; measure single-use plan share before enabling it",
            Gap(AdHocSample(singleUsePlans: null), Enterprise2022RgOff));
    }

    [Fact]
    public void Backup_checksum_default_says_backups_now_fail_on_a_damaged_page_and_checks_page_verify()
    {
        var f = Ok(ChecksumSample(dbs: 3), Enterprise2022RgOff);
        Assert.Equal("EXEC sys.sp_configure N'backup checksum default', 1;\nRECONFIGURE;", f.Statement);
        Assert.Equal(FixRisk.Medium, f.Risk);
        Assert.StartsWith("A backup that used to succeed now FAILS when it reads a damaged page", f.Cost);
        Assert.Contains("costs CPU", f.Cost);
        Assert.Contains("3 databases do not use PAGE_VERIFY CHECKSUM", f.Why);
        Assert.Contains(f.Preconditions, p => p.Kind == FixPreconditionKind.DatabasesPageVerifyChecksum && p.Expected == ObjectFixComposer.NoDatabaseWithoutChecksum);
        Assert.Equal("Fix text unavailable for 'backup checksum default': the option exists from SQL Server 2014 (major version 12) on",
            Gap(ChecksumSample(), new ServerTraits(11, 3, null)));
        Assert.Equal("Fix text unavailable for 'backup checksum default': it is already 1", Gap(ChecksumSample(value: 1), Enterprise2022RgOff));
    }

    [Fact]
    public void Backup_compression_default_states_the_cpu_cost_and_the_edition_limits()
    {
        var f = Ok(CompressionSample(), Standard2019);
        Assert.Equal("EXEC sys.sp_configure N'backup compression default', 1;\nRECONFIGURE;", f.Statement);
        Assert.Equal(FixRisk.Low, f.Risk);
        Assert.StartsWith("Compression spends CPU during every backup that does not say NO_COMPRESSION", f.Cost);
        Assert.Contains("usually much smaller", f.Cost);
        Assert.StartsWith("Express (EngineEdition 4) and Web cannot compress backups. EngineEdition does not tell Web from Standard", f.EditionNote);
        Assert.StartsWith("The server's edition was not read. ", Ok(CompressionSample(), ServerTraits.Unknown).EditionNote);
        Assert.Equal("Fix text unavailable for 'backup compression default': this edition (Express, EngineEdition 4) cannot compress backups",
            Gap(CompressionSample(), new ServerTraits(16, 4, null)));
    }

    [Fact]
    public void File_autogrowth_sets_the_growth_step_and_restores_the_growth_the_audit_read()
    {
        var f = Ok(AutogrowthSample(), Enterprise2022RgOff);
        Assert.Equal("[AppDb] data file [AppDb_data]", f.Target);
        Assert.Equal("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 64MB);", f.Statement);
        Assert.Equal("-- The audit read a growth of 10%.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 10%);", f.Rollback);
        Assert.Equal((FixRisk.Low, FixDisruption.Online, "AppDb"), (f.Risk, f.Disruption, f.Database));
        Assert.Equal(new[] { (FixPreconditionKind.DatabaseOnlineReadWrite, (string?)null, ObjectFixComposer.OnlineReadWrite), (FixPreconditionKind.CapturedValueStillCurrent, "AppDb_data", "10%") },
            f.Preconditions.Select(p => (p.Kind, p.Name, p.Expected)).ToArray());
        Assert.Equal("Set file [AppDb_data] of [AppDb] to grow a fixed 64 MB at a time.", f.Summary);
        Assert.Contains("Each later growth of 64 MB uses instant file initialization", f.Cost);

        var big = Ok(AutogrowthSample(size: 5000m, percent: false, pct: null, mb: 1m), Standard2019);
        Assert.Equal("ALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 512MB);", big.Statement);
        Assert.Equal("-- The audit read a fixed growth of 1 MB.\nALTER DATABASE [AppDb] MODIFY FILE (NAME = N'AppDb_data', FILEGROWTH = 1MB);", big.Rollback);
        Assert.Equal("1 MB", big.Preconditions[1].Expected);

        Assert.Equal("Fix text unavailable for file [AppDb_data] of [AppDb]: it grows a fixed 64 MB, at or above the 64 MB step for a file of 800 MB",
            Gap(AutogrowthSample(percent: false, pct: null, mb: 64m), Enterprise2022RgOff));
        Assert.Contains("autogrowth is off", Gap(AutogrowthSample(percent: false, pct: null, mb: 0m), Enterprise2022RgOff));
        Assert.Contains("O''Brien", Ok(AutogrowthSample(file: "O'Brien"), Enterprise2022RgOff).Statement);
    }

    [Fact]
    public void Instant_file_initialization_has_one_rule_for_both_log_templates_and_the_data_cases()
    {
        // R8: LogGrowth and FileAutogrowth state the log rule through the one helper, word for word.
        const string logRule = "except growths of 64 MB or less on SQL Server 2022 and later, which use instant file initialization.";
        Assert.Contains("The regrow to 832 MB zero-fills the new space and holds up writes to [AppDb] while it does, " + logRule, Ok(LogSample(), Standard2019).Cost);
        var log = Ok(AutogrowthSample(log: true, percent: false, pct: null, mb: 1m, file: "AppDb_log", ifi: true), Enterprise2022RgOff);
        Assert.Contains("Each later growth of 64 MB zero-fills the new space and holds up writes to [AppDb] while it does, " + logRule, log.Cost);
        Assert.Contains("Each log growth also adds virtual log files.", log.Why);

        string Data(bool? ifi, bool? enc) => Ok(AutogrowthSample(ifi: ifi, encrypted: enc), Enterprise2022RgOff).Cost;
        Assert.Contains("uses instant file initialization (instant_file_initialization_enabled = Y and the database is not TDE-encrypted)", Data(true, false));
        Assert.Contains("the service account does not hold instant file initialization (instant_file_initialization_enabled = N)", Data(false, false));
        Assert.Contains("the database is TDE-encrypted, which rules out instant file initialization for data files", Data(true, true));
        Assert.Contains("the audit did not read instant_file_initialization_enabled", Data(null, false));
        Assert.Contains("the audit did not read is_encrypted", Data(true, null));
    }

    [Fact]
    public void Every_sp_configure_name_the_composer_writes_is_the_engines_canonical_spelling()
    {
        foreach (var cls in new[] { FixClass.MaxServerMemory, FixClass.OptimizeForAdHoc, FixClass.BackupChecksumDefault, FixClass.BackupCompressionDefault })
        {
            var (option, sao) = ObjectFixComposer.ConfigOptionOf(cls);
            Assert.Contains(option, SQLTriage.Data.SpConfigureOptionNames.Known);
            Assert.Equal("show advanced options", sao);
        }
        Assert.Equal("max server memory (MB)", ObjectFixComposer.ConfigOptionOf(FixClass.MaxServerMemory).Option);
        foreach (var b in Branches().Where(b => b.Subject is ConfigOptionSubject))
        {
            var f = Ok(b.Subject, b.Traits);
            foreach (System.Text.RegularExpressions.Match m in Regex.Matches(f.Statement + "\n" + f.Rollback, @"sp_configure N'([^']*)'"))
                Assert.Contains(m.Groups[1].Value, SQLTriage.Data.SpConfigureOptionNames.Known);
        }
    }

    [Fact]
    public void Every_template_follows_the_voice_and_placeholder_rules_on_every_trait()
    {
        foreach (var traits in new[] { Enterprise2022RgOff, Standard2019, Standard2025RgOn, ServerTraits.Unknown })
            foreach (var s in Samples())
            {
                var f = ObjectFixComposer.Compose(s, traits).Fix;
                if (f is null) continue;
                foreach (var text in new[] { f.Why, f.Statement, f.Summary, f.Cost, f.Rollback ?? "", f.Verify ?? "", f.EditionNote ?? "" })
                {
                    Assert.False(text.Contains('—') || text.Contains('–') || text.Contains('“') || text.Contains('”')
                                 || text.Contains('‘') || text.Contains('’') || text.Contains('…'), $"{s.Class}: typographic punctuation in: {text}");
                    foreach (var w in Banned)
                        Assert.False(Regex.IsMatch(text, @"\b" + Regex.Escape(w), RegexOptions.IgnoreCase), $"{s.Class}: banned word '{w}' in: {text}");
                    Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
                }
                foreach (var sentence in new[] { f.Why, f.Summary, f.Cost })
                    Assert.True(sentence.TrimEnd().EndsWith('.'), $"{s.Class}: no full stop: {sentence}");
                // F8: a Sql statement may hold ONE named placeholder token and nothing else unresolved.
                var tokens = Regex.Matches(f.Statement, @"<[a-z_]+>").Select(m => m.Value).Distinct().ToList();
                Assert.True(f.Kind == FixKind.Sql ? tokens.Count <= 1 : tokens.Count == 0, $"{s.Class}: placeholders {string.Join(",", tokens)}");
                // IndexDdl I-1: no USE, ever (SET PARSEONLY still executes USE).
                Assert.False(Regex.IsMatch(f.Statement, @"(^|\n|;)\s*USE\s", RegexOptions.IgnoreCase), $"{s.Class}: USE in {f.Statement}");
            }
    }

    // ───────── tempdb data files and forced parameterization (lane change-plan-2b, 2026-10-21) ─────────

    [Fact]
    public void The_tempdb_file_count_is_one_per_processor_up_to_8()
    {
        Assert.Equal(new int?[] { 1, 2, 4, 8, 8, 8, null, null, null },
            new long?[] { 1, 2, 4, 8, 9, 64, 0, -1, null }.Select(SQLTriage.Data.ServerSizing.TempdbDataFileCount).ToArray());
    }

    [Fact]
    public void Tempdb_adds_the_missing_files_at_the_largest_size_and_its_rollback_removes_only_them()
    {
        var f = Ok(TempdbSample(), Enterprise2022RgOff);
        Assert.Equal((FixClass.TempdbFiles, "tempdb data files", "tempdb"), (f.Class, f.Target, f.Database));
        Assert.Equal(string.Join("\n", new[] { 5, 6, 7, 8 }.Select(n =>
            $@"ALTER DATABASE tempdb ADD FILE (NAME = N'temp{n}', FILENAME = N'T:\TempDB\temp{n}.ndf', SIZE = 520MB, FILEGROWTH = 512MB);")), f.Statement);
        Assert.Equal("-- SQL Server can refuse to empty the file while sessions use pages in it (we saw this twice on a test server). Then the file stays and nothing else is lost: run these lines again when tempdb is quiet, or after the next restart, when the file starts empty.\n"
            + string.Join("\n", new[] { 5, 6, 7, 8 }.Select(n =>
                $"EXEC tempdb.sys.sp_executesql N'DBCC SHRINKFILE (N''temp{n}'', EMPTYFILE);';\nALTER DATABASE tempdb REMOVE FILE [temp{n}];")), f.Rollback);
        Assert.Equal((FixRisk.Medium, FixDisruption.Online, FixRollbackKind.Statement), (f.Risk, f.Disruption, f.RollbackKind));
        Assert.Equal(new[] { (FixPreconditionKind.CapturedValueStillCurrent, (string?)null, "4 data files"), (FixPreconditionKind.TempdbVolumeRoom, "tempdev", "at least 2,080 MB free") },
            f.Preconditions.Select(p => (p.Kind, p.Name, p.Expected)).ToArray());
        Assert.All(f.Preconditions, p => Assert.Equal("tempdb", p.Database));
        Assert.StartsWith("Equal tempdb data files, one per logical processor up to 8, spread allocations evenly", f.Why);
        Assert.Contains("tempdb has 4 data files on a server with 8 logical processors, so it needs 8.", f.Why);
        Assert.Contains("The new files are used at once: proportional fill sends new allocations to the emptiest files first", f.Cost);
        Assert.Contains("Adding the new files uses instant file initialization", f.Cost);
        Assert.Contains(@"The change takes 2,080 MB more disk space in T:\TempDB.", f.Cost);
        Assert.Contains("ADD FILE fails if a file named temp5.ndf or temp6.ndf or temp7.ndf or temp8.ndf already exists", f.Cost);
        Assert.StartsWith("Confirm tempdb.sys.database_files shows 8 data files (type 0), each at 520 MB and growing a fixed 512 MB", f.Verify);
        Assert.Equal("Give tempdb at least 8 data files of the same size that grow by the same fixed amount.", f.Summary);
        // Without instant file initialization (or not read, or tempdb encrypted) the zero-fill needs a quiet period (R7).
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(ifi: false), Enterprise2022RgOff).Disruption);
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(ifi: null), Enterprise2022RgOff).Disruption);
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(encrypted: true), Enterprise2022RgOff).Disruption);
    }

    [Fact]
    public void Tempdb_startup_sizes_that_differ_raise_every_file_to_the_next_64_MB_and_the_cost_names_both_sizes()
    {
        var f = Ok(TempdbOld2017Shape(), Enterprise2022RgOff);
        Assert.Equal(string.Join("\n", Enumerable.Range(1, 8).Select(n => $"ALTER DATABASE tempdb MODIFY FILE (NAME = N'{(n == 1 ? "tempdev" : "temp" + n)}', SIZE = 576MB);")), f.Statement);
        Assert.Contains("At the next restart SQL Server recreates tempdb at each file's startup size, and today every data file is 520 MB now but starts at 8 MB.", f.Cost);
        Assert.Contains("so after the change tempdb comes back at 576 MB per file.", f.Cost);
        Assert.Equal(FixRollbackKind.NotReversible, f.RollbackKind);
        Assert.Equal(8, Regex.Matches(f.Rollback!, @"^-- Not reversed: data file N'[a-z0-9]+' was 520 MB \(startup 8 MB\) and keeps the new size of 576 MB\.$", RegexOptions.Multiline).Count);
        Assert.Equal(9, f.Preconditions.Count(p => p.Kind == FixPreconditionKind.CapturedValueStillCurrent));
        Assert.Contains(f.Preconditions, p => p.Name == "temp8" && p.Expected == "520 MB, 512 MB");
        Assert.Contains(f.Preconditions, p => p.Kind == FixPreconditionKind.TempdbVolumeRoom && p.Expected == "at least 448 MB free" && p.Name == "tempdev");
        Assert.Equal(576m, ObjectFixComposer.TempdbTargetSizeMb(520m, true));
        Assert.Equal(576m, ObjectFixComposer.TempdbTargetSizeMb(512m, true));
        Assert.Equal(520m, ObjectFixComposer.TempdbTargetSizeMb(520m, false));
    }

    [Fact]
    public void Tempdb_growth_only_changes_one_growth_online_and_restores_the_percent_it_read()
    {
        var f = Ok(TempdbSample(4, null, null, TFile(1), TFile(2), TFile(3, pct: 10m), TFile(4)), Enterprise2022RgOff);
        Assert.Equal("ALTER DATABASE tempdb MODIFY FILE (NAME = N'temp3', FILEGROWTH = 512MB);", f.Statement);
        Assert.Equal("-- The audit read a growth of 10% for N'temp3'.\nALTER DATABASE tempdb MODIFY FILE (NAME = N'temp3', FILEGROWTH = 10%);", f.Rollback);
        Assert.Equal((FixDisruption.Online, FixRollbackKind.Statement), (f.Disruption, f.RollbackKind));
        Assert.Equal(new[] { ((string?)null, "4 data files"), ("temp3", "520 MB, 10%") },
            f.Preconditions.Select(p => (p.Name, p.Expected)).ToArray());
        Assert.DoesNotContain(f.Preconditions, p => p.Kind == FixPreconditionKind.TempdbVolumeRoom);
        // R8: the growth held by the most files wins; a tie falls to the 64/512 step of the target size.
        Assert.Equal(64m, ObjectFixComposer.TempdbTargetGrowthMb(new[] { TFile(1, growthMb: 512m), TFile(2, growthMb: 64m), TFile(3, growthMb: 64m) }, 520m));
        Assert.Equal(64m, ObjectFixComposer.TempdbTargetGrowthMb(new[] { TFile(1, growthMb: 512m), TFile(2, growthMb: 256m) }, 520m));
        Assert.Equal(512m, ObjectFixComposer.TempdbTargetGrowthMb(new[] { TFile(1, growthMb: 0m), TFile(2, growthMb: 0m) }, 2048m));
    }

    [Fact]
    public void Tempdb_new_names_skip_every_logical_and_physical_name_in_the_subject()
    {
        var odd = new TempdbDataFile("extra", @"T:\TempDB\temp3.ndf", 5, 520m, 520m, false, 512m, null);
        var f = Ok(TempdbSample(4, true, false, TFile(1), TFile(2), odd), Enterprise2022RgOff);
        Assert.Equal(@"ALTER DATABASE tempdb ADD FILE (NAME = N'temp4', FILENAME = N'T:\TempDB\temp4.ndf', SIZE = 520MB, FILEGROWTH = 512MB);", f.Statement);
    }

    // R11 (gate finding 1, 2026-10-21: no subject had two folders, so booking every MB to the first folder stayed green).
    [Fact]
    public void Tempdb_room_is_checked_once_per_folder_with_the_MB_added_in_that_folder()
    {
        // 4 logical processors, 3 files of 520/512/520 MB: the startup sizes differ, so (R1) every file goes to 576 MB and
        // the new file is 576 MB beside tempdev. T:\A = new 576 + tempdev 56 = 632; U:\B = temp2 64 + temp3 56 = 120.
        var f = Ok(TempdbSample(4, true, false, TFile(1, folder: @"T:\A"), TFile(2, 512m, folder: @"U:\B"), TFile(3, folder: @"U:\B")),
            Enterprise2022RgOff);
        Assert.Equal(new[] { ("tempdev", "at least 632 MB free"), ("temp2", "at least 120 MB free") },
            f.Preconditions.Where(p => p.Kind == FixPreconditionKind.TempdbVolumeRoom).Select(p => (p.Name!, p.Expected)).ToArray());
    }

    // R7 (gate finding 2, 2026-10-21: an unread encryption flag counted as Online stayed green).
    [Fact]
    public void Tempdb_add_or_size_is_online_only_when_IFI_is_on_and_tempdb_is_read_as_not_encrypted()
    {
        TempdbDataFile[] three = { TFile(1), TFile(2), TFile(3) };
        Assert.Equal(FixDisruption.Online, Ok(TempdbSample(4, true, false, three), Enterprise2022RgOff).Disruption);
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(4, true, null, three), Enterprise2022RgOff).Disruption);
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(4, true, true, three), Enterprise2022RgOff).Disruption);
        Assert.Equal(FixDisruption.QuietPeriod, Ok(TempdbSample(4, null, false, three), Enterprise2022RgOff).Disruption);
    }

    [Fact]
    public void Tempdb_offers_nothing_when_it_is_right_or_a_fact_is_missing()
    {
        Assert.Equal("Fix text unavailable for the tempdb data files: tempdb already has 8 data files for 8 logical processors, all at 520 MB "
            + "with the same startup size and the same fixed growth of 512 MB",
            Gap(TempdbSample(8, true, false, Enumerable.Range(1, 8).Select(n => TFile(n)).ToArray()), Enterprise2022RgOff));
        // More files than the target is not an offender: SQLTriage never proposes removing a tempdb file.
        Assert.Contains("tempdb already has 12 data files for 16 logical processors", Gap(TempdbSample(16, true, false, Enumerable.Range(1, 12).Select(n => TFile(n)).ToArray()), Enterprise2022RgOff));
        Assert.Contains("the number of logical processors (cpu_count) was not read", Gap(TempdbSample(cpu: null), Enterprise2022RgOff));
        Assert.Contains("the row names database AppDb, not tempdb", Gap(TempdbSample() with { Database = "AppDb" }, Enterprise2022RgOff));
        Assert.Contains("only sys.master_files lists it", Gap(TempdbSample(8, true, false, TFile(1), TFile(2) with { SizeMb = null }), Enterprise2022RgOff));
        Assert.Contains("only tempdb.sys.database_files lists it", Gap(TempdbSample(8, true, false, TFile(1), TFile(2) with { StartupMb = null }), Enterprise2022RgOff));
        Assert.Contains("the growth of data file temp2 was not read", Gap(TempdbSample(8, true, false, TFile(1), TFile(2, growthMb: null)), Enterprise2022RgOff));
    }

    [Fact]
    public void Forced_parameterization_with_a_baseline_is_high_risk_and_carries_the_baseline_pre_check()
    {
        var f = Ok(FpSample(), Enterprise2022RgOff);
        Assert.Equal("ALTER DATABASE [AppDb] SET PARAMETERIZATION FORCED;", f.Statement);
        Assert.Equal("-- The audit read PARAMETERIZATION SIMPLE (is_parameterization_forced = 0) on [AppDb].\nALTER DATABASE [AppDb] SET PARAMETERIZATION SIMPLE;", f.Rollback);
        Assert.Equal((FixRisk.High, FixDisruption.QuietPeriod, FixRollbackKind.Statement, "AppDb", "[AppDb] parameterization"), (f.Risk, f.Disruption, f.RollbackKind, f.Database, f.Target));
        Assert.Equal(new[]
            {
                (FixPreconditionKind.DatabaseOnlineReadWrite, ObjectFixComposer.OnlineReadWrite),
                (FixPreconditionKind.CapturedValueStillCurrent, "SIMPLE"),
                (FixPreconditionKind.QueryStoreBaseline, "READ_WRITE, at least 7 days, at least 6 of the last 7 days covered"),
            }, f.Preconditions.Select(p => (p.Kind, p.Expected)).ToArray());
        Assert.Contains("1,800 single-use plans of [AppDb] hold 240.5 MB of the plan cache.", f.Why);
        Assert.Contains("Query Store on [AppDb] is READ_WRITE with 21.5 days of history and intervals on 7 of the last 7 days", f.Why);
        Assert.Contains("removes the plans of [AppDb] from the plan cache", f.Cost);
        Assert.Contains("TEMPLATE plan guide (sp_get_query_template, then sp_create_plan_guide with @type = N'TEMPLATE' and @hints = N'OPTION(PARAMETERIZATION SIMPLE)')", f.Cost);
        Assert.Contains("never written into the query itself", f.Cost);
        Assert.Contains("After this change the next audit shows check ST-0289 as WARN, because that check warns when any user database uses forced parameterization", f.Cost);
        Assert.Contains("reflect the flush the change causes", f.Verify);
        Assert.Equal("Turn on forced parameterization for [AppDb] once Query Store holds a 7-day baseline.", f.Summary);
    }

    [Fact]
    public void Forced_parameterization_without_a_baseline_says_what_the_server_showed()
    {
        const string first = "Fix text unavailable for the parameterization of [AppDb]: forced parameterization comes after a Query Store baseline of 7 days, and ";
        Assert.Equal(first + "Query Store on [AppDb] is OFF", Gap(FpSample(state: "OFF"), Enterprise2022RgOff));
        Assert.Equal(first + "Query Store on [AppDb] holds 0 days of history", Gap(FpSample(days: 0m, covered: 0), Enterprise2022RgOff));
        Assert.Equal(first + "Query Store on [AppDb] holds 6.99 days of history", Gap(FpSample(days: 6.99m), Enterprise2022RgOff));
        Assert.Equal(first + "Query Store on [AppDb] holds intervals on only 5 of the last 7 days", Gap(FpSample(covered: 5), Enterprise2022RgOff));
        Assert.Equal(first + "the Query Store state of [AppDb] was not read", Gap(FpSample(state: null), Enterprise2022RgOff));
        Assert.Equal(first + "the Query Store history of [AppDb] was not read", Gap(FpSample(days: null), Enterprise2022RgOff));
        Assert.Equal("Fix text unavailable for the parameterization of [AppDb]: it already uses forced parameterization", Gap(FpSample(forced: true), Enterprise2022RgOff));
        Assert.Contains("is_parameterization_forced was not read", Gap(FpSample(forced: null), Enterprise2022RgOff));
        Assert.True(ObjectFixComposer.HasQueryStoreBaseline("READ_WRITE", 7m, 6));
        Assert.False(ObjectFixComposer.HasQueryStoreBaseline("READ_ONLY", 400m, 7));
    }
}
