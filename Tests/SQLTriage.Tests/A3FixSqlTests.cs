/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests;

/// <summary>
/// Lane antigravity-waves-1-7-land, stage A gate fix round A3-1, group f1: gate finding F4 (class K9).
///
/// <para><b>INVARIANT (K9, the reader note).</b> A per-file reader of sys.master_files leaves out every file that is
/// not ONLINE, or whose database is not ONLINE (<c>WHERE d.is_online = 1</c>), and it COUNTS what it leaves out: the
/// count rides the reader's own result as the column <c>not_online_files</c>
/// (<c>VolumeStatsSql.NotOnlineFilesCountExpr</c>), the result carries it (<c>DiskRead.NotOnlineFiles</c>,
/// <c>DiskIoService.Snapshot.NotOnlineFiles</c>) and the surface says
/// <c>VolumeStatsSql.NotOnlineFilesNote</c>. The brief's three rows: every database ONLINE, no note; N files of
/// databases that are not ONLINE, the reader returns N and the surface says so; a login that cannot see a
/// database's status, no note (the file is kept).</para>
///
/// <para><b>ROUND A3-2 (ruling A3-2-R4).</b> The count is the DATA and LOG files (type 0 and 1) that are not online,
/// and no other type: a file of a database that is not ONLINE, or an offline file of an ONLINE database. The sentence
/// is "N database files that are not online are not shown." (N = 1: "1 database file that is not online is not
/// shown."). The Before/after report says it too: the capture keeps the count
/// (<c>CaptureMetrics.DiskNotOnlineFiles</c>) and <c>ChangeVerificationReport.DiskNotes</c> writes one line per
/// capture that left files out. Those facts are red at the round's base 58957e8a by assertion.</para>
///
/// <para><b>ROUND A3-2, PART 2 (gate finding F1, ruling A3-2-R1b).</b> Form F, the volume read of the three cursor
/// space alerts and the two worst-database resolvers, is a CTE whose two joins are HASH joins:
/// <c>FROM fdirs AS d LEFT HASH JOIN fvols</c> inside <c>VolumeStatsSql.CursorFolderVolumesCte</c> and the one final
/// join <c>VolumeStatsSql.CursorFolderVolumesJoin</c>. With plain joins the readers' cost grew with about the square
/// of the file count. Red at the part's base db761121 by assertion (the constant does not exist there).</para>
///
/// <para>Every product member is reached by REFLECTION, so this file compiles on the round's base 3f2f263d, where
/// none of them exists: each fact is red there by assertion. The facts named "source text" read characters of one
/// product file: each is a TRIPWIRE, not a guarantee, and exists because the statement or the markup it checks is
/// not reachable from a test. What the statements return on a server is not proved here: the builder ran them on
/// SQL Server 2017 and 2022 (the lane's scratch, a3fix/f1/f4-final-*.out) and the lane's gate runs them again.</para>
/// </summary>
public sealed class A3FixSqlTests
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Assembly Product = typeof(SQLTriage.Data.SqlSessionSafety).Assembly;

    private readonly ITestOutputHelper _out;

    public A3FixSqlTests(ITestOutputHelper output) => _out = output;

    private static Type Shared()
    {
        var type = Product.GetType("SQLTriage.Data.Services.VolumeStatsSql", throwOnError: false);
        Assert.True(type != null, "SQLTriage.Data.Services.VolumeStatsSql is not in the product assembly");
        return type!;
    }

    private static string Constant(Type type, string name)
    {
        var field = type.GetField(name, Any);
        Assert.True(field != null && field.IsLiteral,
            $"F4: {type.Name}.{name} is not a constant: the reader has no count of the files it leaves out, or no name for it");
        return (string)field!.GetRawConstantValue()!;
    }

    private static string Note(int count)
    {
        var method = Shared().GetMethod("NotOnlineFilesNote", Any, null, new[] { typeof(int) }, null);
        Assert.True(method != null, "F4: VolumeStatsSql.NotOnlineFilesNote(int) does not exist: no surface can say how many files are not shown");
        return (string)method!.Invoke(null, new object[] { count })!;
    }

    /// <summary>The source of one product file. A file that is not on disk FAILS and is named (round A3-6, ruling
    /// A36C-3): a source file is on disk on every build profile, so no profile excuses its absence.</summary>
    private static string Source(string relative)
    {
        var path = Path.Combine(RawPassedScan.RepoRoot().FullName, relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), relative + " is not in this tree (renamed, moved or deleted): this tripwire reads nothing");
        return File.ReadAllText(path);
    }

    private static DataTable Table(bool withCount, params (string Db, string File, int NotOnline)[] rows)
    {
        var table = new DataTable();
        table.Columns.Add("database_name", typeof(string));
        table.Columns.Add("file_name", typeof(string));
        table.Columns.Add("volume_mount_point", typeof(string));
        table.Columns.Add("free_percent", typeof(double));
        table.Columns.Add("server_utc", typeof(DateTime));
        if (withCount) table.Columns.Add("not_online_files", typeof(int));
        foreach (var (db, file, notOnline) in rows)
        {
            var values = new object[] { db, file, @"C:\", 40.0, new DateTime(2026, 12, 1, 10, 0, 0) };
            table.Rows.Add(withCount ? new object[] { values[0], values[1], values[2], values[3], values[4], notOnline } : values);
        }
        return table;
    }

    /// <summary>DiskHeadroomReader.MapAsync over a table, and the NotOnlineFiles of what it returns. Null ONLY when THE
    /// ONE RULE (SQLTriage.Tests.Build.CommunityCompiledOut) proves the community build compiles the reader out
    /// (it removes SQLTriage.Data.Services.ChangeVerification); any other absence fails (round A3-6, ruling A36C-3).</summary>
    private async Task<int?> HeadroomCount(DataTable table)
    {
        var reader = Product.GetType("SQLTriage.Data.Services.ChangeVerification.DiskHeadroomReader", throwOnError: false);
        if (reader == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Data.Services.ChangeVerification.DiskHeadroomReader", _out),
                "DiskHeadroomReader is missing from the product assembly, and the community build is not what removes it (MapAsync)");
            return null;
        }

        var map = reader.GetMethod("MapAsync", Any, null, new[] { typeof(DbDataReader), typeof(CancellationToken) }, null);
        Assert.True(map != null, "DiskHeadroomReader.MapAsync(DbDataReader, CancellationToken) was not found");
        using var rows = table.CreateDataReader();
        var task = (Task)map!.Invoke(null, new object[] { rows, CancellationToken.None })!;
        await task;
        var read = task.GetType().GetProperty("Result")!.GetValue(task)!;

        Assert.Null(read.GetType().GetProperty("State")!.GetValue(read));
        var count = read.GetType().GetProperty("NotOnlineFiles");
        Assert.True(count != null,
            "F4: DiskRead has no NotOnlineFiles: the headroom result does not carry the count of the files the reader left out");
        return (int)count!.GetValue(read)!;
    }

    // ── Row 1: every database ONLINE -> no note ──────────────────────────────────────────────────────────

    [Fact]
    public async Task F4_row1_every_database_online_reads_as_zero_and_no_note()
    {
        Assert.Equal("", Note(0));
        Assert.Equal("", Note(-1));

        var counted = await HeadroomCount(Table(withCount: true, ("a", "a_data", 0), ("a", "a_log", 0)));
        if (counted != null) Assert.Equal(0, counted);
    }

    // ── Row 2: N files of databases that are not ONLINE -> the reader returns N and the surface says so ────

    [Theory]
    [InlineData(2, "2 database files that are not online are not shown.")]
    [InlineData(1200, "1200 database files that are not online are not shown.")]
    public void F4_row2_the_sentence_says_how_many_files_are_not_shown(int count, string expected)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // A culture that groups digits: the number is written the invariant way all the same.
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal(expected, Note(count));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    /// <summary>Ruling A3-2-R4: one file is said in the singular, and the sentence fits an offline file of an online
    /// database as well as a file of a database that is not online.</summary>
    [Fact]
    public void F4_one_file_is_said_in_the_singular()
    {
        var one = Note(1);
        Assert.Equal("1 database file that is not online is not shown.", one);
        Assert.DoesNotContain("files", one, StringComparison.Ordinal);
        Assert.DoesNotContain("of a database", one, StringComparison.Ordinal);
    }

    /// <summary>Ruling A3-2-R4: the count is the data and log files (type 0 ROWS, type 1 LOG) with is_online = 0, over the
    /// one definition of online (dirs). FILESTREAM and FULLTEXT rows are not counted. PROVED live on SQL Server 2017 and
    /// 2022 by the builder (lane scratch a3fix/a32/f4-*.out): an offline data file of an online database, plus an
    /// offline database with a ROWS, a LOG and a type 2 file, count 3.</summary>
    [Fact]
    public void F4_row2_the_count_is_the_data_and_log_files_the_status_filter_leaves_out()
    {
        var shared = Shared();
        Assert.Equal("not_online_files", Constant(shared, "NotOnlineFilesColumn"));
        Assert.Equal("(SELECT COUNT(*) FROM dirs AS o JOIN sys.master_files AS t ON t.database_id = o.database_id AND t.file_id = o.file_id WHERE o.is_online = 0 AND t.[type] IN (0, 1))", Constant(shared, "NotOnlineFilesCountExpr"));
    }

    [Fact]
    public async Task F4_row2_the_headroom_reader_asks_for_the_count_and_its_result_carries_it()
    {
        var reader = Product.GetType("SQLTriage.Data.Services.ChangeVerification.DiskHeadroomReader", throwOnError: false);
        if (reader == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Data.Services.ChangeVerification.DiskHeadroomReader", _out),
                "DiskHeadroomReader is missing from the product assembly, and the community build is not what removes it (Sql)");
            return;
        }

        var sql = Constant(reader, "Sql");
        Assert.Contains("SYSUTCDATETIME() AS server_utc, (SELECT COUNT(*) FROM dirs AS o JOIN sys.master_files AS t ON t.database_id = o.database_id AND t.file_id = o.file_id WHERE o.is_online = 0 AND t.[type] IN (0, 1)) AS not_online_files", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE d.is_online = 1", sql, StringComparison.Ordinal);

        Assert.Equal(3, await HeadroomCount(Table(withCount: true, ("a", "a_data", 3), ("a", "a_log", 3))));
        // A source that sends no count column (the test fake's table) reads as none left out, not as a failure.
        Assert.Equal(0, await HeadroomCount(Table(withCount: false, ("a", "a_data", 0))));
    }

    [Fact]
    public void F4_row2_the_disk_io_inventory_carries_the_count()
    {
        var service = Product.GetType("SQLTriage.Data.Services.DiskIoService", throwOnError: false);
        if (service == null)
        {
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse("SQLTriage.Data.Services.DiskIoService", _out),
                "DiskIoService is missing from the product assembly, and the community build is not what removes it");
            return;
        }

        var snapshot = service.GetNestedType("Snapshot", Any);
        Assert.True(snapshot?.GetProperty("NotOnlineFiles") != null,
            "F4: DiskIoService.Snapshot has no NotOnlineFiles: the /disk-io page cannot say how many files the inventory left out");

        var of = service.GetMethod("NotOnlineFilesOf", Any, null, new[] { typeof(IDataRecord) }, null);
        Assert.True(of != null, "F4: DiskIoService.NotOnlineFilesOf(IDataRecord) does not exist: the inventory does not read the count");

        // The inventory statement's twelve columns; the count is the last one.
        var table = new DataTable();
        foreach (var name in new[] { "database_id", "file_id", "db_name", "logical_name", "physical_name", "type_desc", "size_bytes",
                                     "volume_mount_point", "total_bytes", "available_bytes", "vad", "not_online_files" })
            table.Columns.Add(name, name is "db_name" or "logical_name" or "physical_name" or "type_desc" or "volume_mount_point" ? typeof(string) : typeof(long));
        table.Rows.Add(5L, 1L, "a", "a_data", @"C:\d\a.mdf", "ROWS", 8192L, @"C:\", 100L, 40L, 1L, 4L);
        using (var rows = table.CreateDataReader())
        {
            Assert.True(rows.Read());
            Assert.Equal(4, (int)of!.Invoke(null, new object[] { rows })!);
        }

        table.Columns.Remove("not_online_files");
        using (var rows = table.CreateDataReader())
        {
            Assert.True(rows.Read());
            Assert.Equal(0, (int)of!.Invoke(null, new object[] { rows })!);
        }
    }

    /// <summary>TRIPWIRE (source text): the inventory statement is a local constant of GetInventoryAsync.</summary>
    [Fact]
    public void F4_row2_source_text_the_disk_io_inventory_asks_for_the_count_and_hands_it_to_the_snapshot()
    {
        var source = Source("Data/Services/DiskIoService.cs");

        Assert.Contains("\" + VolumeStatsSql.NotOnlineFilesCountExpr + @\" AS \" + VolumeStatsSql.NotOnlineFilesColumn + @\"", source, StringComparison.Ordinal);
        Assert.Contains("notOnlineFiles = NotOnlineFilesOf(rdr);", source, StringComparison.Ordinal);
        Assert.Contains("NotOnlineFiles = notOnlineFiles", source, StringComparison.Ordinal);
    }

    /// <summary>TRIPWIRE (source text): the line is Razor markup.</summary>
    [Fact]
    public void F4_row2_source_text_the_disk_io_page_shows_the_line()
    {
        var page = Source("Pages/DiskIo.razor");

        Assert.Contains("@if (_snapshot.NotOnlineFiles > 0)", page, StringComparison.Ordinal);
        Assert.Contains("@VolumeStatsSql.NotOnlineFilesNote(_snapshot.NotOnlineFiles)", page, StringComparison.Ordinal);
    }

    // ── Row 3: a login that cannot see a database's status -> no note (the file is kept) ─────────────────────

    [Fact]
    public void F4_row3_a_status_the_login_cannot_see_keeps_the_file_so_it_is_not_counted()
    {
        var shared = Shared();
        var online = Constant(shared, "OnlineFilter");
        var dirs = Constant(shared, "FolderRepresentativesCte");

        // NULL status (the login cannot see the database) reads as ONLINE, so is_online = 1 and the file is kept ...
        Assert.StartsWith("ISNULL(CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(mf.database_id), 'Status')), N'ONLINE') = N'ONLINE'", online, StringComparison.Ordinal);
        Assert.Contains("CASE WHEN " + online + " THEN 1 ELSE 0 END AS is_online", dirs, StringComparison.Ordinal);
        // ... and the count is of is_online = 0 only, over that same dirs.
        var count = Constant(shared, "NotOnlineFilesCountExpr");
        Assert.StartsWith("(SELECT COUNT(*) FROM dirs AS o ", count, StringComparison.Ordinal);
        Assert.Contains("WHERE o.is_online = 0 AND", count, StringComparison.Ordinal);
    }

    // ── Ruling A3-2-R1b (gate finding F1): Form F is a CTE whose two joins are HASH joins ───────────────────

    /// <summary>
    /// Every text that joins <c>filevols</c> holds <c>VolumeStatsSql.CursorFolderVolumesCte</c> verbatim (with its
    /// inner <c>LEFT HASH JOIN fvols</c>) and the one shared final join <c>VolumeStatsSql.CursorFolderVolumesJoin</c>,
    /// once, and no join without the hint. The texts are FOUND, not listed: every shipped Config body and .sql file
    /// (a JSON parse, <see cref="ProductSqlTexts.ReadShippedFiles"/>) and every string constant of AlertSubjectResolver
    /// (reflection) that names <c>filevols</c>. Finding them by that name reads CHARACTERS: a TRIPWIRE, not the
    /// guarantee. The five known ones are the liveness control. What the hints do on a server is not proved here: the
    /// builder timed the texts on SQL Server 2017 and 2022 (lane scratch a3fix/a32b/timing.md).
    /// </summary>
    [Fact]
    public void F1_every_text_that_joins_filevols_holds_the_shared_hashed_join()
    {
        var shared = Shared();
        var joinField = shared.GetField("CursorFolderVolumesJoin", Any);
        Assert.True(joinField != null && joinField.IsLiteral,
            "F1: VolumeStatsSql.CursorFolderVolumesJoin is not a constant: the five Form F readers share no final join, so nothing holds its HASH hint");
        var join = (string)joinField!.GetRawConstantValue()!;
        var cte = Constant(shared, "CursorFolderVolumesCte");

        Assert.Equal("FROM @f f LEFT HASH JOIN filevols v ON v.database_id = f.dbid AND v.file_id = f.fileid", join);
        Assert.Contains("FROM fdirs AS d LEFT HASH JOIN fvols AS v ON v.dir_key = d.dir_key)", cte, StringComparison.Ordinal);
        Assert.Equal(1, A2SitesD1Tests.Count(cte, "JOIN"));

        var resolver = Product.GetType("SQLTriage.Data.Services.AlertSubjectResolver", throwOnError: false);
        Assert.True(resolver != null, "fixture: SQLTriage.Data.Services.AlertSubjectResolver is not in the product assembly");

        var texts = new List<(string Name, string Sql)>();
        foreach (var field in resolver!.GetFields(Any | BindingFlags.DeclaredOnly).Where(f => f.IsLiteral && f.FieldType == typeof(string)))
            texts.Add(("AlertSubjectResolver." + field.Name, (string)field.GetRawConstantValue()!));
        foreach (var body in ProductSqlTexts.ReadShippedFiles())
            texts.Add((body.Key, body.Sql));
        texts = texts.Where(t => t.Sql.Contains("filevols", StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var known in new[]
                 {
                     "AlertSubjectResolver.LogSpaceWorstSql", "AlertSubjectResolver.DataSpaceWorstSql",
                     "Config/alert-definitions.json::log_space_full:query", "Config/alert-definitions.json::database_space_full:query",
                     "Config/alert-definitions.json::filegroup_space:query",
                 })
            Assert.True(texts.Any(t => t.Name == known), $"liveness: {known} was not found among the texts that join filevols");

        var problems = new List<string>();
        foreach (var (name, sql) in texts)
        {
            _out.WriteLine("FORM F " + name);
            if (!sql.Contains(cte, StringComparison.Ordinal))
                problems.Add($"{name}: does not hold VolumeStatsSql.CursorFolderVolumesCte verbatim (its inner join is LEFT HASH JOIN fvols)");
            if (A2SitesD1Tests.Count(sql, join) != 1)
                problems.Add($"{name}: holds VolumeStatsSql.CursorFolderVolumesJoin {A2SitesD1Tests.Count(sql, join)} time(s), not once");
            if (A2SitesD1Tests.Count(sql, "JOIN") != 2 || A2SitesD1Tests.Count(sql, "LEFT HASH JOIN") != 2)
                problems.Add($"{name}: holds {A2SitesD1Tests.Count(sql, "JOIN")} JOIN(s), {A2SitesD1Tests.Count(sql, "LEFT HASH JOIN")} of them LEFT HASH JOIN; Form F has two joins and both carry the hint");
        }
        Assert.True(problems.Count == 0, "F1 (ruling A3-2-R1b): " + string.Join(Environment.NewLine, problems));
    }

    // ── Ruling A3-2-R4: the Before/after report names the files a capture's disk read left out ──────────────

    private const string VerificationNs = "SQLTriage.Data.Services.ChangeVerification.";

    /// <summary>A stored capture of the given kind whose disk read left out <paramref name="notOnline"/> files, built by
    /// reflection. Null ONLY when THE ONE RULE proves the community build compiles the change verification loop out;
    /// any other absence fails (round A3-6, ruling A36C-3).</summary>
    private object? CaptureWith(string kind, int notOnline)
    {
        var metricsType = Product.GetType(VerificationNs + "CaptureMetrics", throwOnError: false);
        var rowType = Product.GetType(VerificationNs + "CaptureRow", throwOnError: false);
        if (metricsType == null || rowType == null)
        {
            var absent = VerificationNs + (metricsType == null ? "CaptureMetrics" : "CaptureRow");
            Assert.True(SQLTriage.Data.BuildModules.Community && SQLTriage.Tests.Build.CommunityCompiledOut.Excuse(absent, _out),
                absent + " is missing from the product assembly, and the community build is not what removes it");
            return null;
        }

        var kept = metricsType.GetProperty("DiskNotOnlineFiles");
        Assert.True(kept != null && kept.PropertyType == typeof(int),
            "F4: CaptureMetrics has no DiskNotOnlineFiles: a capture does not keep how many files its disk read left out, so the report cannot say it");
        var metrics = Activator.CreateInstance(metricsType)!;
        kept!.SetValue(metrics, notOnline);

        var ctor = Assert.Single(rowType.GetConstructors());
        var args = new List<object?>();
        foreach (var p in ctor.GetParameters())
        {
            var type = p.ParameterType;
            if (type == metricsType) args.Add(metrics);
            else if (type.IsEnum) args.Add(Enum.Parse(type, p.Name == "Kind" ? kind : "Done"));
            else if (type == typeof(long)) args.Add(1L);
            else if (type == typeof(int)) args.Add(1);
            else if (type == typeof(DateTime)) args.Add(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
            else if (type == typeof(string) && p.Name == "PlanId") args.Add("plan");
            else args.Add(null);   // the optional times and the failure text
        }
        return ctor.Invoke(args.ToArray());
    }

    /// <summary>The change-plan text row: a capture that left nothing out adds no line; one that left files out adds
    /// its name and THE ONE SENTENCE. A capture that was not taken (null) adds nothing.</summary>
    [Theory]
    [InlineData(0, null)]
    [InlineData(2, "1 hour: 2 database files that are not online are not shown.")]
    [InlineData(1, "1 hour: 1 database file that is not online is not shown.")]
    public void F4_the_before_after_report_names_the_files_a_capture_left_out(int notOnline, string? expected)
    {
        var capture = CaptureWith("H1", notOnline);
        if (capture == null) return;

        var report = Product.GetType(VerificationNs + "ChangeVerificationReport", throwOnError: false);
        Assert.True(report != null, "fixture: ChangeVerificationReport was not found beside CaptureRow");
        var notes = report!.GetMethod("DiskNotes", Any);
        Assert.True(notes != null,
            "F4: ChangeVerificationReport.DiskNotes does not exist: the Before/after report does not name the files a capture's disk read left out");

        var captures = Array.CreateInstance(capture.GetType(), 2);
        captures.SetValue(capture, 1);   // [0] stays null: a capture that was not taken
        var lines = ((System.Collections.IEnumerable)notes!.Invoke(null, new object[] { captures })!).Cast<string>().ToList();

        if (expected == null) Assert.Empty(lines);
        else Assert.Equal(new[] { expected }, lines);
    }

    /// <summary>TRIPWIRE (source text): that the capture keeps the count, the report builds the lines and the PDF prints
    /// them is read from three product files. The capture's metric (DiskHeadroomMetric) is not reachable from a unit
    /// test without the whole capture rig, so its line is held here alone. The PDF IS reachable
    /// (ChangeVerificationPdf.Build is public static; re-gate A3R-UI-02): its print loop is also held by BEHAVIOUR, on
    /// the built PDF's text, in Gated/A2SitesD1GatedTests.F4_the_before_after_pdf_prints_the_line_of_a_capture_that_left_files_out.
    /// The two PDF lines below stay as a tripwire beside it.</summary>
    [Fact]
    public void F4_source_text_the_capture_keeps_the_count_and_the_report_prints_it()
    {
        var capture = Source("Data/Services/ChangeVerification/ChangeVerificationCapture.cs");
        var report = Source("Data/Services/ChangeVerification/ChangeVerificationReport.cs");
        var pdf = Source("Data/Services/ChangeVerification/ChangeVerificationPdf.cs");

        Assert.Contains("into.DiskNotOnlineFiles = read.NotOnlineFiles;", capture, StringComparison.Ordinal);
        Assert.Contains("DiskNotes = DiskNotes(", report, StringComparison.Ordinal);
        Assert.Contains("Metrics(c, report.Rows, report.DiskNotes)", pdf, StringComparison.Ordinal);
        Assert.Contains("foreach (var note in diskNotes)", pdf, StringComparison.Ordinal);
    }
}
