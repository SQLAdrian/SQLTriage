/* In the name of God, the Merciful, the Compassionate */

namespace SQLTriage.Data.Services;

/// <summary>
/// THE ONE TEXT for reading <c>sys.dm_os_volume_stats</c> over more than one file, and for splitting a server file
/// path (lane antigravity-waves-1-7-land, class K9; W4-01, W4-17, bundle-app-review-verified-fixes m5).
///
/// <para><b>INVARIANT A.</b> A reader of <c>sys.dm_os_volume_stats</c> over more than one file calls it ONCE PER
/// FOLDER, never once per file: files in one folder sit on one volume, so the lowest (database_id, file_id) of the
/// folder stands for it. The representative is picked from ONLINE databases and ONLINE files only (ruling K9-R1,
/// <see cref="OnlineFilter"/>): the function returns no row for a file of an OFFLINE database (PROVED on SQL Server
/// 2017, 14.0.2150.2, 2026-12-01, lane probe P-K9), and an unfiltered pick would then lose the volume of every
/// other file in that folder. FILESTREAM (type 2) and FULLTEXT (type 4) rows are directories that can sit on another
/// volume, and a URL file has no folder on this server, so each of those keeps a key of its own; so does a name with
/// no separator. A file is never dropped because its folder has no volume row: a reader LEFT JOINs <c>vols</c>.</para>
///
/// <para><b>WHAT A PER-FILE READER LEAVES OUT, AND WHY</b> (gate A3, findings F6 and F4). A reader that lists files
/// keeps <c>WHERE d.is_online = 1</c>: a file that is not ONLINE, or whose database is not ONLINE, is left out BY THAT
/// STATUS FILTER, whether or not the function has a volume row for it. An OFFLINE database has none; an EMERGENCY
/// database has one per file and its files are left out all the same (PROVED on SQL Server 2017, 14.0.2150.2, gate
/// A3). The DATA and LOG files left out are COUNTED, never dropped silently: the reader adds
/// <see cref="NotOnlineFilesCountExpr"/> as the column <see cref="NotOnlineFilesColumn"/> and the surface shows
/// <see cref="NotOnlineFilesNote"/>.</para>
///
/// <para><b>A PER-FILE READER JOINS <c>vols</c> WITH A HASH HINT</b> (gate A3, finding F2; ruling A3-2-R2):
/// <c>LEFT HASH JOIN vols AS v</c>. The hint makes the server build <c>vols</c> ONCE. With a plain join SQL Server 2022
/// ran <c>vols</c> again for every file row, so the cost grew with the square of the file count (about 9 s at 350
/// files, measured by the gate and by the fix round). The hint keeps the statement a pure SELECT, which the change
/// verification loop's read-only tripwire needs. Pins: A2SitesD1GatedTests (DiskHeadroomReader) and
/// A2SitesD1Tests.K9_source_text_the_disk_io_inventory_composes_the_shared_folder_representatives (Disk IO). THE CLASS
/// (re-gate A3R-MUT-2): every product SQL text that joins <c>vols</c> is found, not listed, and must carry the hint:
/// VolsHashJoinCensusTests.Every_text_that_joins_vols_carries_the_hash_hint (a tripwire on the characters
/// <c>JOIN vols</c>). A text that only aggregates over <c>vols</c> (<c>FROM vols</c>) joins nothing and is not in it.</para>
///
/// <para><b>FORM F IS A CTE WHOSE TWO JOINS ARE HASH JOINS</b> (gate A3, finding F1; ruling A3-2-R1b):
/// <c>FROM fdirs AS d LEFT HASH JOIN fvols</c> inside <see cref="CursorFolderVolumesCte"/>, and
/// <see cref="CursorFolderVolumesJoin"/> where the statement joins <c>filevols</c> back to <c>@f</c>. With plain joins
/// the engine could run the per-folder volume read again for every row of <c>@f</c>, so the cost grew with about the
/// square of the file count: about 12 to 15 s near 650 files for the three data readers (gate A3,
/// a3/sql/k9-scale-*.out), against about 3 s at the lane base. Each
/// hint forces ONE build of the input it names. A join hint also makes the server keep the join order as written, for
/// the whole statement (it says so in a warning); that written order is the one the fix round timed, rows equal to
/// the lane base at every file count on both versions (lane scratch a3fix/a32/timing.md, a3fix/a32b/timing.md). The
/// form stays a pure SELECT: the resolvers' allow list (AlertSubjectResolverSqlTests, a safety check) refuses an
/// INSERT ... SELECT into a table variable, so the volumes are not kept in one. Pins: A3FixSqlTests.F1_every_text_that_joins_filevols_holds_the_shared_hashed_join,
/// VolumeStatsPerFolderCensusTests and A2SitesD1Tests.K9_the_space_resolvers_read_the_volume_once_per_folder_in_Form_F.</para>
///
/// <para><b>INVARIANT B.</b> Every shipped SQL that splits a server file path works for <c>C:\d\x.mdf</c>,
/// <c>/var/opt/mssql/data/x.mdf</c>, <c>https://acct/c/x.mdf</c> and a name with no separator:
/// <see cref="FileNameOf"/> and <see cref="FolderWithSeparatorOf"/> are the only split forms.</para>
///
/// <para><b>THE CENSUSES</b> (Tests/SQLTriage.Tests): <c>VolumeStatsPerFolderCensusTests</c> requires every product
/// SQL text that calls the function (C# literals, Razor pages, Config JSON, shipped .sql files) to carry these
/// texts verbatim or to hold an exempt row with its reason; <c>PhysicalNameSplitCensusTests</c> requires every
/// separator split to be one of the two forms below. A C# reader composes the constants into its statement
/// (they are <c>const</c>, so a <c>const string</c> statement can hold them); a JSON body or a .sql file holds the
/// same characters, and the census compares them with these constants.</para>
///
/// <para><b>HOW A sys.master_files READER USES IT.</b>
/// <c>WITH {FolderRepresentativesCte} SELECT ... FROM dirs AS d JOIN sys.master_files AS mf ON mf.database_id =
/// d.database_id AND mf.file_id = d.file_id LEFT HASH JOIN vols AS v ON v.dir_key = d.dir_key WHERE d.is_online = 1</c>.
/// Files with <c>is_online = 0</c> are the ones the reader leaves out and counts (the paragraph above). A reader whose file list is the
/// space alerts' cursor table uses <see cref="CursorFolderVolumesCte"/> instead.</para>
///
/// <para>The texts use nothing newer than <c>sys.dm_os_volume_stats</c> itself (SQL Server 2008 R2 SP1). That is read,
/// not run, by the builder; the lane's gate runs each changed statement on SQL Server 2017 and 2022.</para>
/// </summary>
public static class VolumeStatsSql
{
    /// <summary>
    /// The folder key of one file, over a row source aliased <c>mf</c> with the columns <c>[type]</c>,
    /// <c>physical_name</c>, <c>database_id</c> and <c>file_id</c> (sys.master_files, or a derived table that names its
    /// columns so). FILESTREAM, FULLTEXT, URL and no-separator names get the key <c>?database_id:file_id</c> (a
    /// question mark cannot start an absolute path); every other file gets its folder, separator included, as
    /// <see cref="FolderWithSeparatorOf"/> writes it. DATALENGTH / 2, not LEN: LEN ignores trailing spaces and REVERSE
    /// does not, and physical_name is nvarchar.
    /// </summary>
    public const string DirKeyExpr =
        "CASE WHEN mf.[type] IN (2, 4) OR mf.physical_name LIKE N'http%' OR CHARINDEX(N'\\', REPLACE(mf.physical_name, N'/', N'\\')) = 0 "
        + "THEN N'?' + CONVERT(nvarchar(11), mf.database_id) + N':' + CONVERT(nvarchar(11), mf.file_id) "
        + "ELSE LEFT(mf.physical_name, DATALENGTH(mf.physical_name) / 2 + 1 - CHARINDEX(N'\\', REVERSE(REPLACE(mf.physical_name, N'/', N'\\')) + N'\\')) END";

    /// <summary>
    /// Ruling K9-R1 (lane brief section 6): the file is ONLINE and so is its database, over the alias <c>mf</c>.
    /// It names no <c>sys.databases</c>, so a login that cannot see a database's row loses nothing it had: where the
    /// status is not visible (NULL) the file is kept, as before this rule. OFFLINE, RESTORING, RECOVERY_PENDING,
    /// SUSPECT and EMERGENCY databases are skipped. sys.master_files.state alone cannot see an OFFLINE database:
    /// its files keep state 0 (PROVED, probe P-K9).
    /// </summary>
    public const string OnlineFilter =
        "ISNULL(CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(mf.database_id), 'Status')), N'ONLINE') = N'ONLINE' AND mf.state = 0";

    /// <summary>
    /// <c>dirs AS (...), vols AS (...)</c>, with no leading WITH, for a reader whose file list is sys.master_files.
    /// <c>dirs</c>: one row per file (database_id, file_id, dir_key, is_online). <c>vols</c>: one row per folder that
    /// has an online file and a volume row (dir_key, volume_mount_point, volume_id, logical_volume_name,
    /// file_system_type, total_bytes, available_bytes); sys.dm_os_volume_stats runs once per such folder.
    /// </summary>
    public const string FolderRepresentativesCte =
        "dirs AS (SELECT mf.database_id, mf.file_id, " + DirKeyExpr + " AS dir_key, "
        + "CASE WHEN " + OnlineFilter + " THEN 1 ELSE 0 END AS is_online FROM sys.master_files AS mf), "
        + "vols AS (SELECT r.dir_key, v.volume_mount_point, v.volume_id, v.logical_volume_name, v.file_system_type, v.total_bytes, v.available_bytes "
        + "FROM (SELECT d.dir_key, d.database_id, d.file_id, ROW_NUMBER() OVER (PARTITION BY d.dir_key ORDER BY d.database_id, d.file_id) AS rn "
        + "FROM dirs AS d WHERE d.is_online = 1) AS r "
        + "CROSS APPLY sys.dm_os_volume_stats(r.database_id, r.file_id) AS v WHERE r.rn = 1)";

    /// <summary>
    /// FORM F: <c>fdirs AS (...), fvols AS (...), filevols AS (...)</c>, with no leading WITH, for the space alerts and
    /// their worst-database resolvers, whose file list is the table variable <c>@f</c> a cursor fills from each
    /// database's sys.database_files. <c>@f</c> must hold <c>dbid</c>, <c>fileid</c>, <c>ft</c> (the file's type) and
    /// <c>pn</c> (its physical_name). <c>filevols</c> has one row per <c>@f</c> row (database_id, file_id,
    /// available_bytes), NULL where the folder has no volume row; the statement joins it back with
    /// <see cref="CursorFolderVolumesJoin"/>, never with a join of its own. No online filter: the cursor
    /// walks only databases that are ONLINE and that the login can enter.
    /// <para>The join inside <c>filevols</c> is <c>LEFT HASH JOIN fvols</c> (gate A3, finding F1; ruling A3-2-R1b; the
    /// class comment says why). LEFT: a file is never dropped for want of a volume row. HASH: <c>fvols</c>, the one
    /// call per folder, is built once. Tests: A3FixSqlTests.F1_every_text_that_joins_filevols_holds_the_shared_hashed_join and
    /// VolumeStatsPerFolderCensusTests.The_shared_texts_hold_the_folder_key_the_online_rule_and_one_call_each.</para>
    /// </summary>
    public const string CursorFolderVolumesCte =
        "fdirs AS (SELECT mf.database_id, mf.file_id, " + DirKeyExpr + " AS dir_key "
        + "FROM (SELECT f.dbid AS database_id, f.fileid AS file_id, f.ft AS [type], f.pn AS physical_name FROM @f AS f) AS mf), "
        + "fvols AS (SELECT r.dir_key, v.available_bytes "
        + "FROM (SELECT d.dir_key, d.database_id, d.file_id, ROW_NUMBER() OVER (PARTITION BY d.dir_key ORDER BY d.database_id, d.file_id) AS rn "
        + "FROM fdirs AS d) AS r "
        + "CROSS APPLY sys.dm_os_volume_stats(r.database_id, r.file_id) AS v WHERE r.rn = 1), "
        + "filevols AS (SELECT d.database_id, d.file_id, v.available_bytes FROM fdirs AS d LEFT HASH JOIN fvols AS v ON v.dir_key = d.dir_key)";

    /// <summary>
    /// THE ONE FINAL JOIN OF FORM F (gate A3, finding F1; ruling A3-2-R1b): the FROM clause of the statement that reads
    /// <c>@f</c> beside its volumes. It joins <c>filevols</c> of <see cref="CursorFolderVolumesCte"/> back per file,
    /// LEFT so that a file with no volume row stays, with a HASH hint so that <c>filevols</c> is built once. FIVE texts
    /// hold it: AlertSubjectResolver.LogSpaceWorstSql and DataSpaceWorstSql compose this constant, and the alert bodies
    /// log_space_full, database_space_full and filegroup_space in Config/alert-definitions.json hold the same
    /// characters after <see cref="CursorFolderVolumesCte"/>. A statement that joins <c>filevols</c> any other way is
    /// red in A3FixSqlTests.F1_every_text_that_joins_filevols_holds_the_shared_hashed_join, which finds
    /// its texts by the name <c>filevols</c> (a TRIPWIRE on characters); an alert and its resolver are also held to one
    /// FROM clause by WorstDatabaseResolverSqlCensusTests.TheResolverMeasuresWhatTheAlertMeasures (ScriptDom).
    /// </summary>
    public const string CursorFolderVolumesJoin =
        "FROM @f f LEFT HASH JOIN filevols v ON v.database_id = f.dbid AND v.file_id = f.fileid";

    /// <summary>
    /// The name of the column a per-file sys.master_files reader adds to every row (gate A3, finding F4): how many
    /// data and log files its <c>WHERE d.is_online = 1</c> left out. Readers: DiskHeadroomReader (DiskRead.NotOnlineFiles) and the
    /// Disk IO inventory (DiskIoService.Snapshot.NotOnlineFiles). Tests: A3FixSqlTests.
    /// </summary>
    public const string NotOnlineFilesColumn = "not_online_files";

    /// <summary>
    /// The count behind <see cref="NotOnlineFilesColumn"/> (ruling A3-2-R4): a scalar subquery over <c>dirs</c> of
    /// <see cref="FolderRepresentativesCte"/>, the DATA and LOG files (type 0 ROWS, type 1 LOG) with
    /// <c>is_online = 0</c>, and no other type. That is every data and log file of a database that is not ONLINE, and
    /// an offline FILE of an ONLINE database. ONE definition of online: <c>dirs.is_online</c>. <c>dirs</c> carries no
    /// type column (four other shipped bodies compose it, so it is not changed), hence the join to sys.master_files.
    /// 0 when every database and file is ONLINE, and 0 for a login that cannot see a database's status: the status
    /// reads NULL and <see cref="OnlineFilter"/> keeps the file. Test: A3FixSqlTests.
    /// </summary>
    public const string NotOnlineFilesCountExpr =
        "(SELECT COUNT(*) FROM dirs AS o JOIN sys.master_files AS t ON t.database_id = o.database_id AND t.file_id = o.file_id "
        + "WHERE o.is_online = 0 AND t.[type] IN (0, 1))";

    /// <summary>
    /// THE ONE SENTENCE a surface shows for <see cref="NotOnlineFilesColumn"/> (gate A3, finding F4; ruling A3-2-R4),
    /// empty when the count is 0. It says "database files that are not online", which is true of both shapes the count
    /// holds: a file of a database that is not online, and an offline file of an online database. Surfaces: /disk-io
    /// (Pages/DiskIo.razor) and the Before/after report (ChangeVerificationText.DiskNotOnlineLine). Test: A3FixSqlTests.
    /// </summary>
    public static string NotOnlineFilesNote(int count) =>
        count <= 0 ? ""
        : count == 1 ? "1 database file that is not online is not shown."
        : count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " database files that are not online are not shown.";

    /// <summary>
    /// The file name at the end of a server path: everything after the last <c>\</c> or <c>/</c>, or the whole value
    /// when it holds neither. The slash is read as a backslash and one backslash is appended before the search, so
    /// CHARINDEX never returns 0 and RIGHT never gets a negative length (the Msg 536 of the old backslash-only form).
    /// <paramref name="column"/> is the nvarchar column or variable, as the statement names it.
    /// </summary>
    public static string FileNameOf(string column) =>
        "RIGHT(" + column + ", CHARINDEX(N'\\', REVERSE(REPLACE(" + column + ", N'/', N'\\')) + N'\\') - 1)";

    /// <summary>
    /// The folder of a server path WITH its last separator (<c>C:\d\</c>, <c>/var/opt/mssql/data/</c>,
    /// <c>https://acct/c/</c>), or an empty string when the value holds no separator. Same guard as
    /// <see cref="FileNameOf"/>. <paramref name="column"/> must be nvarchar (DATALENGTH / 2 is its length in
    /// characters, trailing spaces counted, as REVERSE counts them).
    /// </summary>
    public static string FolderWithSeparatorOf(string column) =>
        "LEFT(" + column + ", DATALENGTH(" + column + ") / 2 + 1 - CHARINDEX(N'\\', REVERSE(REPLACE(" + column + ", N'/', N'\\')) + N'\\'))";
}
