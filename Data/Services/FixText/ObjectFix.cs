/* In the name of God, the Merciful, the Compassionate */

// ── FIX TEXT FOR NAMED OBJECTS (lane sqltriage-fix-text-for-named-objects, 2026-10-14) ─────────────────
//
// INVARIANT I-1. Every finding that names an object of one of the seven FixClass values shows ONE concrete
// change for THAT object, built by ONE composer: ObjectFixComposer (static, pure). Nothing else constructs an
// ObjectFix: FixTextInvariantCensusTests.ObjectFix_is_constructed_only_by_the_composer reads the product IL.
// I-2. FixClass is the census anchor: each value has exactly one FixSubject subtype, one composer template and
// one OffenderContract entry, both directions (FixTextInvariantCensusTests.Every_fix_class_has_one_subject_one_template_one_contract_entry).
// I-3. Advice only: SQLTriage never runs a composed fix. Nothing in this namespace references a System.Data or
// Microsoft.Data.SqlClient type (FixTextInvariantCensusTests.The_fix_text_namespace_references_no_data_access_type).
// I-6. Composed fixes are fix-step content: ObjectFixProducer fills a result only when FixStepsPresenter.Allows.

#nullable enable

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SQLTriage.Data.Services.FixText;

/// <summary>The classes of named-object finding that get a composed fix: the seven CONFIG-FROZEN FIX classes, then the
/// five instance-configuration classes of lane change-plan-2-config-fix-templates (2026-10-16, Stage A), then the two of
/// lane change-plan-2b (tempdb data files, forced parameterization; 2026-10-21). Append only:
/// a run stores the NAME (JsonStringEnumConverter), never the number, but ChangePlanBuilder.Order sorts by value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixClass
{
    MissingIndex, ImplicitConversion, Spill, MemoryGrant, LogGrowth, StaleStatistics, HeapForwarding,
    MaxServerMemory, OptimizeForAdHoc, BackupChecksumDefault, BackupCompressionDefault, FileAutogrowth,
    // Lane change-plan-2b-tempdb-and-forced-parameterization (2026-10-21).
    TempdbFiles, ForcedParameterization,
}

/// <summary>Sql = a statement the DBA can run as written (at most ONE named placeholder such as &lt;backup_path&gt;).
/// Instruction = a change the DBA makes in client code or a query (SQLTriage never rewrites client code).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixKind { Sql, Instruction }

// ── CHANGE PLAN FIELDS (lane change-plan-1-plan-from-audit, 2026-10-15) ───────────────────────────────────────
// Every value below is set by ObjectFixComposer, per branch, from the subject measured on THAT server. Unset = 0 is
// what a run written before this lane deserialises to: the composer never emits it (FixTextInvariantCensusTests.
// Every_fix_class_has_one_subject_one_template_one_contract_entry, its loop over ObjectFixComposerTests.Branches), and
// ChangePlanService refuses a run that holds it.

/// <summary>How likely the change is to hurt the workload if it goes wrong.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixRisk { Unset = 0, Low, Medium, High }

/// <summary>What the change does to the workload while it runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixDisruption { Unset = 0, Online, OnlineEditionLimited, QuietPeriod, Offline }

/// <summary>What <see cref="ObjectFix.Rollback"/> holds: a statement, a sentence saying why none exists, or a sentence
/// saying the server is not changed (an instruction for the application owner).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixRollbackKind { Unset = 0, Statement, NotReversible, NoServerChange }

/// <summary>A fact the change needs to still be true when it runs. Each kind has ONE read-only probe
/// (ChangePlanProbes; census ChangePlanProbeCensusTests).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FixPreconditionKind { Unset = 0, DatabaseOnlineReadWrite, EditionOffersOnline, CapturedValueStillCurrent, LogBackupRecent, BackupFolderKnown, DatabasesPageVerifyChecksum, TempdbVolumeRoom, QueryStoreBaseline }

/// <summary>
/// One pre-change check of one fix. Same shape as <see cref="ObjectFix"/> (sealed, get-only, ONE constructor) and
/// constructed only by <see cref="ObjectFixComposer"/> (FixTextInvariantCensusTests.ObjectFix_is_constructed_only_by_the_composer
/// covers both types). Names are raw (never bracketed): the probe passes them as parameters.
/// </summary>
public sealed class FixPrecondition
{
    [JsonConstructor]
    public FixPrecondition(FixPreconditionKind kind, string database, string? schema, string? @object, string? name, string expected)
    {
        Kind = kind;
        Database = database ?? "";
        Schema = schema;
        Object = @object;
        Name = name;
        Expected = expected ?? "";
    }

    public FixPreconditionKind Kind { get; }

    /// <summary>The database the check is about ("" for an instance-level check).</summary>
    public string Database { get; }

    public string? Schema { get; }
    public string? Object { get; }

    /// <summary>The secondary name: the log file's logical name, the workload group, or the statistic.</summary>
    public string? Name { get; }

    /// <summary>The value the check must read, in the probe's own format (see ChangePlanProbes.Judge).</summary>
    public string Expected { get; }
}

/// <summary>The object a fix is about. <see cref="Schema"/> and <see cref="Object"/> are empty for a database-level
/// subject (the log).</summary>
public abstract record FixSubject(string Database, string Schema, string Object)
{
    /// <summary>The class this subject's facts belong to (one subtype per class: the census pins it).</summary>
    public abstract FixClass Class { get; }
}

/// <summary>A column of a missing-index suggestion, by its usage in sys.dm_db_missing_index_columns.</summary>
public enum IndexColumnUsage { Equality, Inequality, Include }

public sealed record MissingIndexColumn(string Name, IndexColumnUsage Usage);

public sealed record MissingIndexSubject(string Database, string Schema, string Object,
    IReadOnlyList<MissingIndexColumn> Columns, decimal? Impact, long? Seeks) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.MissingIndex;
}

/// <summary><see cref="ConvertedTo"/> is the type the plan converts the column TO (the type the query compares it as);
/// <see cref="DeclaredType"/> is the column's own type when it was read, else null.</summary>
public sealed record ImplicitConversionSubject(string Database, string Schema, string Object,
    string Column, string ConvertedTo, string? DeclaredType, string QueryLabel) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.ImplicitConversion;
}

/// <summary>One column of a Sort operator, in sort order.</summary>
public sealed record SortColumn(string Database, string Schema, string Table, string Column, bool Ascending);

/// <summary>A spilling statement. <see cref="StatementText"/> is the statement's text (the hint is read from it).</summary>
public sealed record SpillSubject(string Database, string Schema, string Object,
    string QueryLabel, string StatementText, long? Spills, long? GrantKb, long? UsedKb,
    IReadOnlyList<SortColumn> SortColumns) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.Spill;
}

/// <summary>A memory grant. <see cref="Waiting"/> true = a live waiter; false = the largest unused grant in the plan cache.</summary>
public sealed record MemoryGrantSubject(string Database, string Schema, string Object,
    string QueryLabel, string StatementText, long? GrantKb, long? UsedKb, long? IdealKb, bool Waiting,
    string? WorkloadGroup, decimal? GroupCapPercent) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.MemoryGrant;
}

/// <summary>A database's log file. Schema and Object are empty.</summary>
public sealed record LogGrowthSubject(string Database, string? LogFile, string? Recovery, string? ReuseWait,
    long? Vlfs, decimal? SizeMb, decimal? GrowthMb, bool? PercentGrowth, string? LastLogBackup) : FixSubject(Database, "", "")
{
    public override FixClass Class => FixClass.LogGrowth;
}

public sealed record StaleStatisticsSubject(string Database, string Schema, string Object,
    string Statistic, bool NoRecompute, long? Rows, long? ModificationCounter, string? LastUpdated) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.StaleStatistics;
}

public sealed record HeapForwardingSubject(string Database, string Schema, string Object,
    long? ForwardedRecords, long? Pages, int? NonclusteredIndexes) : FixSubject(Database, Schema, Object)
{
    public override FixClass Class => FixClass.HeapForwarding;
}

// ── INSTANCE CONFIGURATION (lane change-plan-2-config-fix-templates, 2026-10-16, Stage A) ─────────────────────────────
// I-C1: every instance-configuration fix the FixText composer and the change plan offer is built by ObjectFixComposer
// from a subject MEASURED on that server. R6: an sp_configure subject carries the option's configured value (what the
// rollback restores), value_in_use (what Verify reads) and is_advanced, plus the measured 'show advanced options'
// value, so the composer raises that option only when it must and puts it back LAST.

/// <summary>An sp_configure option as read from sys.configurations: <see cref="Value"/> (configured), <see cref="InUse"/>
/// (value_in_use), <see cref="IsAdvanced"/>, and <see cref="ShowAdvanced"/> = the configured value of 'show advanced
/// options'. Instance-level: Database and Schema are empty, Object is the option name as the check sent it.</summary>
public abstract record ConfigOptionSubject(string Object, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced)
    : FixSubject("", "", Object);

/// <summary>Max server memory (MB). <see cref="PhysicalMb"/> = sys.dm_os_sys_info physical_memory_kb / 1024;
/// <see cref="MinMb"/> = the configured min server memory (MB).</summary>
public sealed record MaxServerMemorySubject(string Object, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced,
    long? PhysicalMb, long? MinMb) : ConfigOptionSubject(Object, Value, InUse, IsAdvanced, ShowAdvanced)
{
    public override FixClass Class => FixClass.MaxServerMemory;
}

/// <summary>Optimize for ad hoc workloads, with the single-use ad hoc plans in the plan cache when they were read.</summary>
public sealed record OptimizeForAdHocSubject(string Object, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced,
    long? SingleUsePlans, decimal? SingleUseMb) : ConfigOptionSubject(Object, Value, InUse, IsAdvanced, ShowAdvanced)
{
    public override FixClass Class => FixClass.OptimizeForAdHoc;
}

/// <summary>Backup checksum default, with the count of databases whose PAGE_VERIFY is not CHECKSUM when it was read.</summary>
public sealed record BackupChecksumDefaultSubject(string Object, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced,
    long? DatabasesWithoutChecksum) : ConfigOptionSubject(Object, Value, InUse, IsAdvanced, ShowAdvanced)
{
    public override FixClass Class => FixClass.BackupChecksumDefault;
}

/// <summary>Backup compression default. The edition comes from <see cref="ServerTraits"/>, never from the subject.</summary>
public sealed record BackupCompressionDefaultSubject(string Object, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced)
    : ConfigOptionSubject(Object, Value, InUse, IsAdvanced, ShowAdvanced)
{
    public override FixClass Class => FixClass.BackupCompressionDefault;
}

/// <summary>One data or log file's autogrowth (sys.master_files). Object = the file's logical name; Schema is empty.
/// <see cref="GrowthPct"/> is set only for a percent growth, <see cref="GrowthMb"/> only for a fixed one.
/// <see cref="Ifi"/> = sys.dm_server_services instant_file_initialization_enabled = 'Y' (null = not read);
/// <see cref="Encrypted"/> = sys.databases.is_encrypted (null = not read).</summary>
public sealed record FileAutogrowthSubject(string Database, string Object, bool IsLog, decimal? SizeMb, bool? PercentGrowth,
    decimal? GrowthPct, decimal? GrowthMb, bool? Ifi, bool? Encrypted) : FixSubject(Database, "", Object)
{
    public override FixClass Class => FixClass.FileAutogrowth;
}

// ── TEMPDB DATA FILES AND FORCED PARAMETERIZATION (lane change-plan-2b-tempdb-and-forced-parameterization, 2026-10-21) ──

/// <summary>One tempdb DATA file (type 0), joined on <see cref="FileId"/> across tempdb.sys.database_files and
/// sys.master_files (database_id 2). <see cref="SizeMb"/> = the CURRENT size (database_files), null when that view has no
/// row for the file; <see cref="StartupMb"/> = the size tempdb is recreated at on restart (master_files), null when that
/// view has no row. <see cref="GrowthMb"/> is set only for a fixed growth, <see cref="GrowthPct"/> only for a percent one.</summary>
public sealed record TempdbDataFile(string Name, string Path, int FileId, decimal? SizeMb, decimal? StartupMb, bool PercentGrowth,
    decimal? GrowthMb, decimal? GrowthPct);

/// <summary>tempdb's data files. Database is the db the row named (the composer, not the reader, decides that a row not
/// about tempdb gets no fix); Schema and Object are empty. <see cref="CpuCount"/> = sys.dm_os_sys_info.cpu_count;
/// <see cref="Ifi"/> = instant_file_initialization_enabled = 'Y'; <see cref="Encrypted"/> = tempdb's own
/// sys.databases.is_encrypted. Null = not read.</summary>
public sealed record TempdbFilesSubject(string Database, long? CpuCount, bool? Ifi, bool? Encrypted, IReadOnlyList<TempdbDataFile> Files)
    : FixSubject(Database, "", "")
{
    public override FixClass Class => FixClass.TempdbFiles;
}

/// <summary>One user database's parameterization setting and its Query Store baseline. <see cref="IsForced"/> =
/// sys.databases.is_parameterization_forced; <see cref="QueryStoreState"/> = sys.database_query_store_options.actual_state_desc;
/// <see cref="QsHistoryDays"/> = days from the oldest sys.query_store_runtime_stats_interval.start_time to now, computed ON
/// THE SERVER; <see cref="QsCoveredDays"/> = how many of the last 7 UTC dates hold at least one interval (server-side).
/// The single-use plan evidence is for this database. Null = not read.</summary>
public sealed record ForcedParameterizationSubject(string Database, bool? IsForced, string? QueryStoreState, decimal? QsHistoryDays,
    int? QsCoveredDays, long? SingleUsePlans, decimal? SingleUseMb) : FixSubject(Database, "", "")
{
    public override FixClass Class => FixClass.ForcedParameterization;
}

/// <summary>
/// What the composer knows about the server. Resource Governor is offered when EngineEdition is 3 (Enterprise,
/// Developer, Evaluation) or 8 (Managed Instance), or EngineEdition 2 (Standard) on major version 17 or later; ONLINE
/// only on EngineEdition 3 or 8. Never keyed on the edition NAME. <see cref="RgEnabled"/> null = not read.
/// </summary>
public sealed record ServerTraits(int MajorVersion, int EngineEdition, bool? RgEnabled)
{
    /// <summary>Nothing known: no ONLINE, no Resource Governor branch.</summary>
    public static readonly ServerTraits Unknown = new(0, 0, null);

    public bool OffersResourceGovernor => EngineEdition is 3 or 8 || (EngineEdition == 2 && MajorVersion >= 17);

    public bool OffersOnline => EngineEdition is 3 or 8;
}

/// <summary>
/// ONE concrete change for ONE named object. A sealed class with get-only properties and ONE constructor (no record,
/// no init, no with), so a fix can only be made where the census allows: inside <see cref="ObjectFixComposer"/>.
/// The constructor is public only so that a persisted run (QuickCheckResultStore) reads back; System.Text.Json calls it
/// by reflection, which the IL census does not see and does not need to.
/// </summary>
public sealed class ObjectFix
{
    [JsonConstructor]
    public ObjectFix(FixClass @class, FixKind kind, string target, string why, string statement, string summary, string cost,
        string? database, FixRisk risk, FixDisruption disruption, string? editionNote,
        IReadOnlyList<FixPrecondition>? preconditions, string? rollback, FixRollbackKind rollbackKind, string? verify)
    {
        Class = @class;
        Kind = kind;
        Target = target;
        Why = why;
        Statement = statement;
        Summary = summary;
        Cost = cost;
        Database = database;
        Risk = risk;
        Disruption = disruption;
        EditionNote = editionNote;
        Preconditions = preconditions ?? System.Array.Empty<FixPrecondition>();
        Rollback = rollback;
        RollbackKind = rollbackKind;
        Verify = verify;
    }

    public FixClass Class { get; }
    public FixKind Kind { get; }

    /// <summary>The object, quoted: [db].[schema].[table] (or [db].[schema].[table].[column], or [db] for the log).</summary>
    public string Target { get; }

    /// <summary>Why this change helps, one sentence, benefit first.</summary>
    public string Why { get; }

    /// <summary>The T-SQL (Kind Sql) or the instruction (Kind Instruction).</summary>
    public string Statement { get; }

    /// <summary>One sentence for alerts: what to do to the named object, no statement, no cost.</summary>
    public string Summary { get; }

    /// <summary>What it blocks, the log it writes, how long it runs relative to the object, any edition limit.</summary>
    public string Cost { get; }

    // ── change plan fields (null / Unset only in a run written before lane change-plan-1) ──

    /// <summary>The database the object lives in, raw ("" for an instance-level change such as a workload group).</summary>
    public string? Database { get; }

    public FixRisk Risk { get; }
    public FixDisruption Disruption { get; }

    /// <summary>What the server's edition changes about this fix (ONLINE or not), or null when it changes nothing.</summary>
    public string? EditionNote { get; }

    /// <summary>The live checks to run before the change. Never empty for a composed fix.</summary>
    public IReadOnlyList<FixPrecondition> Preconditions { get; }

    /// <summary>How to undo it, naming the value captured on this server, or why it cannot be undone.</summary>
    public string? Rollback { get; }

    public FixRollbackKind RollbackKind { get; }

    /// <summary>How to confirm the change took effect.</summary>
    public string? Verify { get; }
}

/// <summary>The composer's answer: a fix, or the I-7 sentence saying why none is offered for the named object.</summary>
public sealed record ObjectFixOutcome(ObjectFix? Fix, string? Unavailable)
{
    internal static ObjectFixOutcome Of(ObjectFix fix) => new(fix, null);

    /// <summary>"Fix text unavailable for &lt;object&gt;: &lt;reason&gt;" (I-7).</summary>
    internal static ObjectFixOutcome None(string objectLabel, string reason) =>
        new(null, $"Fix text unavailable for {objectLabel}: {reason}");
}
