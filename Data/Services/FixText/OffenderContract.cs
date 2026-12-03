/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace SQLTriage.Data.Services.FixText;

/// <summary>One &lt;o&gt; element read. Two independent halves:
/// <list type="bullet">
/// <item>the FIX half: <see cref="Subject"/>, or <see cref="Error"/> = the I-7 reason a row that ASKED for a fix
/// (it carries <c>fix_class</c>) could not be mapped. A row without <c>fix_class</c> has neither: it is a named object
/// with no fix template, and adds no "Fix text unavailable" line (framework-m1, contract v1).</item>
/// <item>the ROW half (framework-m1, NOT edition-gated): <see cref="Object"/>, or <see cref="RowError"/> = why the
/// v1 row (identity, kind, measure, reason) could not be read. Fail-open: the verdict never changes.</item>
/// </list></summary>
public sealed record OffenderRead(FixSubject? Subject, string ObjectLabel, string? Error,
    SQLTriage.Data.Findings.FindingObject? Object = null, string? RowError = null);

/// <summary>The whole column read once: the root's <c>total</c> (null when absent or unreadable, with
/// <see cref="TotalError"/> saying why) and at most <see cref="OffenderContract.MaxOffenders"/> rows.</summary>
public sealed record OffenderSet(int? Total, IReadOnlyList<OffenderRead> Rows, string? TotalError);

/// <summary>
/// The app side of the offender XML contract (corpus SCHEMA.md documents the check side). A corpus check that names
/// objects of a fix class returns them ON ITS VERDICT ROW as ONE extra column, <see cref="ColumnName"/> (xml, NULL when
/// none): an <c>&lt;offenders&gt;</c> root and one <c>&lt;o fix_class="..." db="..." schema="..." object="..." .../&gt;</c>
/// per object, worst first, at most <see cref="MaxOffenders"/>. Numbers are invariant-culture, dates ISO 8601, booleans
/// 0/1. Per class (wire name: attributes; children):
/// <list type="bullet">
/// <item><c>missing-index</c>: impact (the DMV improvement measure: avg_total_user_cost * avg_user_impact / 100 * (seeks +
/// scans), NOT a percent), seeks (user seeks plus user scans); children <c>&lt;c name="col" usage="EQUALITY|INEQUALITY|INCLUDE"/&gt;</c>
/// from sys.dm_db_missing_index_columns.</item>
/// <item><c>implicit-conversion</c>: column, converted_to, query, declared_type (optional). Produced by the plan-probe in
/// C# today; the wire form exists so a T-SQL check could send it.</item>
/// <item><c>spill</c>: query, statement (at most 4000 characters), spills, grant_kb, used_kb; children
/// <c>&lt;s db="" schema="" table="" column="" asc="1"/&gt;</c> in sort order.</item>
/// <item><c>memory-grant</c>: query, statement, grant_kb, used_kb and ideal_kb (each absent when NULL: a live waiter has no
/// used memory yet), waiting (0/1); group and group_cap_pct only
/// for a live waiter (a plan-cache entry carries neither, and the composer then offers no Resource Governor value).</item>
/// <item><c>log-growth</c> (schema and object empty): log_file, recovery, reuse_wait, vlfs, size_mb, percent_growth (0/1),
/// growth_mb (present ONLY for a fixed growth), last_log_backup (absent when none).</item>
/// <item><c>stale-statistics</c>: stat, no_recompute, rows, mod_counter, last_updated.</item>
/// <item><c>heap-forwarding</c>: forwarded, pages, nc_indexes.</item>
/// <item>Instance configuration (lane change-plan-2-config-fix-templates, 2026-10-16; kind <c>config-option</c>, db and
/// schema empty, object = the option name). Every one carries value (sys.configurations.value, the configured value),
/// value_in_use, is_advanced (0/1) and show_advanced (the configured value of 'show advanced options'). Per class:
/// <c>max-server-memory</c>: also physical_mb (sys.dm_os_sys_info physical_memory_kb / 1024) and min_mb (the configured
/// min server memory). <c>optimize-for-ad-hoc</c>: optional single_use_plans and single_use_mb (single-use ad hoc plans in
/// sys.dm_exec_cached_plans). <c>backup-checksum-default</c>: optional dbs_without_checksum (databases other than tempdb
/// whose page_verify_option is not CHECKSUM). <c>backup-compression-default</c>: nothing more.</item>
/// <item><c>file-autogrowth</c> (kind <c>file</c>, schema empty, object = the file's logical name): is_log (0/1), size_mb,
/// percent_growth (0/1); growth_pct (present ONLY for a percent growth), growth_mb (present ONLY for a fixed growth), ifi
/// (instant_file_initialization_enabled = 'Y', 0/1, absent when not read), is_encrypted (sys.databases, absent when not
/// read).</item>
/// <item><c>tempdb-files</c> (lane change-plan-2b, 2026-10-21; kind <c>database</c>, db <c>tempdb</c>, schema and object empty,
/// measure = the data-file count, unit <c>files</c>): optional cpu_count (sys.dm_os_sys_info), ifi
/// (instant_file_initialization_enabled = 'Y', 0/1) and is_encrypted (tempdb's own sys.databases.is_encrypted, 0/1), each
/// absent when not read; one or more children <c>&lt;f name="" path="" size_mb="" startup_mb="" percent_growth="0|1"
/// file_id="" growth_mb="" growth_pct=""/&gt;</c>, one per data file (type 0), joined on file_id across
/// tempdb.sys.database_files (name, size_mb = the CURRENT size, size / 128.0 unrounded) and sys.master_files database_id 2
/// (path = physical_name, startup_mb = the size tempdb is recreated at). A file listed by only one view is sent with the
/// other view's size as an EMPTY attribute (size_mb="" or startup_mb=""): the composer then offers no fix and says so.
/// growth_mb is present ONLY for a fixed growth, growth_pct ONLY for a percent growth. The reader takes the database as
/// sent: the composer, not the reader, decides that a row not about tempdb gets no fix.</item>
/// <item><c>forced-parameterization</c> (lane change-plan-2b, 2026-10-21; kind <c>database</c>, db = the user database,
/// schema and object empty): every class attribute optional, absent when not read: parameterization_forced
/// (sys.databases.is_parameterization_forced, 0/1), qs_state (sys.database_query_store_options.actual_state_desc),
/// qs_history_days (days from the oldest sys.query_store_runtime_stats_interval.start_time to SYSUTCDATETIME(), computed on
/// the server), qs_covered_days (how many of the last 7 UTC dates hold an interval, computed on the server),
/// single_use_plans and single_use_mb (single-use plans of that database in sys.dm_exec_cached_plans).</item>
/// </list>
/// The corpus twin of this wire form (corpus-v2/finding-contract.json and SCHEMA.md) follows in the corpus: the app's
/// test-data copy carries these five entries from this lane on.
/// Parsed with an XML reader (structure, never a regex), DTDs prohibited and no resolver. An element the app cannot map
/// is an <see cref="OffenderRead.Error"/>, never dropped silently (I-7). Census: FixTextInvariantCensusTests (one entry
/// per <see cref="FixClass"/>, both directions).
/// </summary>
public static class OffenderContract
{
    /// <summary>The verdict row's column, read BY NAME (I-8: a check without it behaves exactly as before).</summary>
    public const string ColumnName = "offenders";

    public const int MaxOffenders = 5;

    // ───────── contract v1 (framework-m1): every <o> is a row per object ─────────
    // The definition lives ONCE in the corpus (corpus-v2/finding-contract.json); the app's byte-identical test-data
    // copy is pinned, and these tables are compared with it both directions, by
    // FindingObjectContractTests.The_readers_match_the_contract_copy_both_directions. Change one, change the other.

    /// <summary>Always present on every &lt;o&gt; (empty string when a part does not apply).</summary>
    internal static readonly IReadOnlyList<string> IdentityAttributes = new[] { "db", "schema", "object" };

    /// <summary>Required on every &lt;o&gt; (v1). A row missing one is a <see cref="OffenderRead.RowError"/>.</summary>
    internal static readonly IReadOnlyList<string> RequiredAttributes = new[] { "db", "schema", "object", "kind", "measure", "reason" };

    /// <summary>Optional on every &lt;o&gt; (v1). <c>fix_class</c> absent = a named object with no fix template.</summary>
    internal static readonly IReadOnlyList<string> OptionalAttributes = new[] { "unit", "fix_class" };

    /// <summary>The closed list of <c>kind</c> values this app knows. An unknown kind is a row error (fail-open).</summary>
    internal static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "availability-group", "cluster-node", "column", "config-option", "connection", "database", "error-log-line",
        "file", "filegroup", "index", "job", "linked-server", "listener", "login", "module", "query", "query-plan",
        "replica", "session", "statistic", "table", "user", "volume",
    };

    /// <summary>THE wire names, one per class.</summary>
    internal static readonly IReadOnlyDictionary<string, FixClass> WireNames = new Dictionary<string, FixClass>(StringComparer.Ordinal)
    {
        ["missing-index"] = FixClass.MissingIndex,
        ["implicit-conversion"] = FixClass.ImplicitConversion,
        ["spill"] = FixClass.Spill,
        ["memory-grant"] = FixClass.MemoryGrant,
        ["log-growth"] = FixClass.LogGrowth,
        ["stale-statistics"] = FixClass.StaleStatistics,
        ["heap-forwarding"] = FixClass.HeapForwarding,
        ["max-server-memory"] = FixClass.MaxServerMemory,
        ["optimize-for-ad-hoc"] = FixClass.OptimizeForAdHoc,
        ["backup-checksum-default"] = FixClass.BackupChecksumDefault,
        ["backup-compression-default"] = FixClass.BackupCompressionDefault,
        ["file-autogrowth"] = FixClass.FileAutogrowth,
        ["tempdb-files"] = FixClass.TempdbFiles,
        ["forced-parameterization"] = FixClass.ForcedParameterization,
    };

    /// <summary>One reader per class: element -> subject (throws <see cref="OffenderFormatException"/> with the reason).</summary>
    internal static readonly IReadOnlyDictionary<FixClass, Func<XElement, FixSubject>> Readers = new Dictionary<FixClass, Func<XElement, FixSubject>>
    {
        [FixClass.MissingIndex] = MissingIndex,
        [FixClass.ImplicitConversion] = ImplicitConversion,
        [FixClass.Spill] = Spill,
        [FixClass.MemoryGrant] = MemoryGrant,
        [FixClass.LogGrowth] = LogGrowth,
        [FixClass.StaleStatistics] = StaleStatistics,
        [FixClass.HeapForwarding] = HeapForwarding,
        [FixClass.MaxServerMemory] = MaxServerMemory,
        [FixClass.OptimizeForAdHoc] = OptimizeForAdHoc,
        [FixClass.BackupChecksumDefault] = BackupChecksumDefault,
        [FixClass.BackupCompressionDefault] = BackupCompressionDefault,
        [FixClass.FileAutogrowth] = FileAutogrowth,
        [FixClass.TempdbFiles] = TempdbFiles,
        [FixClass.ForcedParameterization] = ForcedParameterization,
    };

    /// <summary>
    /// One offender element could not be read as its class. INV-AUTH (lane handled-exception-text-in-results-and-api,
    /// build round 2, 2026-10-27): the message is CONSTANT text (the rule the element broke) and reaches the check
    /// result's fix-text gap unchanged (registered in <see cref="SafeErrorText.AuthoredRefusals"/>;
    /// <c>AuthoredRefusalCensusTests</c> goes red on a non-constant construction). Build round 3: the attribute's NAME
    /// is part of the rule again ("attribute 'column' is missing"): it is a literal at every reader, passed through the
    /// private helpers Req/ReqName/Long/Dec/Bool, and the census follows a private helper's parameter to every call site
    /// (FindingObjectContractTests pins the name per attribute). The VALUE the server sent goes in
    /// <see cref="AuthoredRefusalException.LogDetail"/>: the log only.
    /// </summary>
    internal sealed class OffenderFormatException : AuthoredRefusalException
    {
        /// <param name="message">CONSTANT text (AuthoredRefusalCensusTests).</param>
        public OffenderFormatException(string message) : base(message, null) { }
    }

    /// <summary>Reads the column's value: the rows only (see <see cref="Read"/>). Null or blank = no offenders (an empty
    /// list). Never throws.</summary>
    public static IReadOnlyList<OffenderRead> Parse(string? xml) => Read(xml).Rows;

    /// <summary>Reads the column's value ONCE: the root's <c>total</c> and each row's two halves (fix and v1 row).
    /// Null or blank = no offenders. Never throws.</summary>
    public static OffenderSet Read(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return new OffenderSet(null, Array.Empty<OffenderRead>(), null);
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1_000_000,
            };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (Exception ex)
        {
            var e = "the offenders column is not well-formed XML (" + SafeErrorText.ForResult(ex, null) + ")";
            return new OffenderSet(null, new[] { new OffenderRead(null, "this finding", e, null, e) }, null);
        }
        if (doc.Root is not { } root || root.Name.LocalName != "offenders")
        {
            const string e = "the offenders column has no <offenders> root";
            return new OffenderSet(null, new[] { new OffenderRead(null, "this finding", e, null, e) }, null);
        }

        int? total = null;
        string? totalError = null;
        var t = (string?)root.Attribute("total");
        if (t is null) totalError = "the <offenders> root has no total";
        else if (int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) total = n;
        else totalError = $"the <offenders> root's total is not a whole number: '{t}'";

        var list = new List<OffenderRead>();
        foreach (var o in root.Elements().Take(MaxOffenders))
            list.Add(ReadOne(o));
        return new OffenderSet(total, list, totalError);
    }

    private static OffenderRead ReadOne(XElement o)
    {
        var label = LabelOf(o);
        if (o.Name.LocalName != "o")
        {
            var e = $"an element <{o.Name.LocalName}> is not an offender (<o>)";
            return new OffenderRead(null, label, e, null, e);
        }
        var (obj, rowError) = ReadObject(o);
        var wire = (string?)o.Attribute("fix_class");
        // v1: no fix_class = a named object with no fix template. No fix half, so no "Fix text unavailable" line.
        if (wire is null) return new OffenderRead(null, label, null, obj, rowError);
        if (string.IsNullOrWhiteSpace(wire)) return new OffenderRead(null, label, "the offender has no fix_class", obj, rowError);
        if (!WireNames.TryGetValue(wire, out var cls))
            return new OffenderRead(null, label, $"this SQLTriage version does not know fix_class '{wire}'", obj, rowError);
        try { return new OffenderRead(Readers[cls](o), label, null, obj, rowError); }
        catch (OffenderFormatException ex) { return new OffenderRead(null, label, SafeErrorText.ForResult(ex, null), obj, rowError); }
    }

    /// <summary>The v1 row: identity, kind, measure, unit, reason. Independent of the fix half (a row may have one
    /// without the other). Never throws.</summary>
    private static (SQLTriage.Data.Findings.FindingObject? Object, string? Error) ReadObject(XElement o)
    {
        foreach (var a in RequiredAttributes)
            if (o.Attribute(a) is null) return (null, $"attribute '{a}' is missing");
        var kind = (string)o.Attribute("kind")!;
        if (!Kinds.Contains(kind)) return (null, $"this SQLTriage version does not know kind '{kind}'");
        try
        {
            return (new SQLTriage.Data.Findings.FindingObject((string)o.Attribute("db")!, (string)o.Attribute("schema")!,
                (string)o.Attribute("object")!, kind, (string)o.Attribute("measure")!, (string?)o.Attribute("unit"),
                (string)o.Attribute("reason")!), null);
        }
        catch (ArgumentException ex) { return (null, SafeErrorText.ForResult(ex, null)); }
    }

    /// <summary>db.schema.object as sent (the log class names the database's log).</summary>
    private static string LabelOf(XElement o)
    {
        var parts = new[] { "db", "schema", "object" }.Select(a => (string?)o.Attribute(a)).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        if (parts.Count == 0) return "an unnamed object";
        if ((string?)o.Attribute("fix_class") == "log-growth") return "the log of " + parts[0];
        return string.Join(".", parts);
    }

    // ───────── attribute readers ─────────

    private static string Req(XElement e, string name)
    {
        var v = (string?)e.Attribute(name);
        if (v is null) throw new OffenderFormatException("attribute '" + name + "' is missing");
        return v;
    }

    private static string ReqName(XElement e, string name)
    {
        var v = Req(e, name);
        if (string.IsNullOrWhiteSpace(v)) throw new OffenderFormatException("attribute '" + name + "' is empty");
        return v;
    }

    private static string? Opt(XElement e, string name) => (string?)e.Attribute(name) is { Length: > 0 } v ? v : null;

    private static long? Long(XElement e, string name, bool required)
    {
        var v = required ? Req(e, name) : Opt(e, name);
        if (v is null) return null;
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        if (decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == Math.Truncate(d)) return (long)d;
        throw new OffenderFormatException("attribute '" + name + "' is not a whole number") { LogDetail = "value '" + v + "'" };
    }

    private static decimal? Dec(XElement e, string name, bool required)
    {
        var v = required ? Req(e, name) : Opt(e, name);
        if (v is null) return null;
        if (decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        throw new OffenderFormatException("attribute '" + name + "' is not a number") { LogDetail = "value '" + v + "'" };
    }

    private static bool? Bool(XElement e, string name, bool required)
    {
        var v = required ? Req(e, name) : Opt(e, name);
        return v switch
        {
            null => null,
            "1" => true,
            "0" => false,
            _ => throw new OffenderFormatException("attribute '" + name + "' is not 0 or 1") { LogDetail = "value '" + v + "'" },
        };
    }

    // ───────── per class ─────────

    private static FixSubject MissingIndex(XElement o)
    {
        var cols = new List<MissingIndexColumn>();
        foreach (var c in o.Elements("c"))
        {
            var usage = Req(c, "usage").ToUpperInvariant() switch
            {
                "EQUALITY" => IndexColumnUsage.Equality,
                "INEQUALITY" => IndexColumnUsage.Inequality,
                "INCLUDE" => IndexColumnUsage.Include,
                var u => throw new OffenderFormatException("a missing-index column usage is not EQUALITY, INEQUALITY or INCLUDE") { LogDetail = "usage '" + u + "'" },
            };
            cols.Add(new MissingIndexColumn(ReqName(c, "name"), usage));
        }
        if (!cols.Any(c => c.Usage != IndexColumnUsage.Include))
            throw new OffenderFormatException("the missing-index offender names no key column");
        return new MissingIndexSubject(ReqName(o, "db"), ReqName(o, "schema"), ReqName(o, "object"), cols,
            Dec(o, "impact", false), Long(o, "seeks", false));
    }

    private static FixSubject ImplicitConversion(XElement o) =>
        new ImplicitConversionSubject(ReqName(o, "db"), ReqName(o, "schema"), ReqName(o, "object"),
            ReqName(o, "column"), ReqName(o, "converted_to"), Opt(o, "declared_type"), Req(o, "query"));

    private static FixSubject Spill(XElement o)
    {
        var sorts = o.Elements("s").Select(s => new SortColumn(ReqName(s, "db"), ReqName(s, "schema"), ReqName(s, "table"),
            ReqName(s, "column"), Bool(s, "asc", false) ?? true)).ToList();
        return new SpillSubject(ReqName(o, "db"), Opt(o, "schema") ?? "", Opt(o, "object") ?? "",
            Req(o, "query"), Req(o, "statement"), Long(o, "spills", false), Long(o, "grant_kb", false), Long(o, "used_kb", false), sorts);
    }

    private static FixSubject MemoryGrant(XElement o) =>
        new MemoryGrantSubject(ReqName(o, "db"), Opt(o, "schema") ?? "", Opt(o, "object") ?? "",
            Req(o, "query"), Req(o, "statement"), Long(o, "grant_kb", false), Long(o, "used_kb", false), Long(o, "ideal_kb", false),
            Bool(o, "waiting", false) ?? false, Opt(o, "group"), Dec(o, "group_cap_pct", false));

    private static FixSubject LogGrowth(XElement o) =>
        new LogGrowthSubject(ReqName(o, "db"), ReqName(o, "log_file"), ReqName(o, "recovery"), Opt(o, "reuse_wait"),
            Long(o, "vlfs", true), Dec(o, "size_mb", true), Dec(o, "growth_mb", false), Bool(o, "percent_growth", true),
            Opt(o, "last_log_backup"));

    private static FixSubject StaleStatistics(XElement o) =>
        new StaleStatisticsSubject(ReqName(o, "db"), ReqName(o, "schema"), ReqName(o, "object"), ReqName(o, "stat"),
            Bool(o, "no_recompute", true)!.Value, Long(o, "rows", true), Long(o, "mod_counter", true), Opt(o, "last_updated"));

    private static FixSubject HeapForwarding(XElement o)
    {
        var nc = Long(o, "nc_indexes", true);
        return new HeapForwardingSubject(ReqName(o, "db"), ReqName(o, "schema"), ReqName(o, "object"),
            Long(o, "forwarded", true), Long(o, "pages", true), nc is null ? null : (int)Math.Min(int.MaxValue, nc.Value));
    }

    // Instance configuration: the four sys.configurations facts every sp_configure class carries (read in this order,
    // so a missing attribute is reported by its own name).
    private static (string Option, long? Value, long? InUse, bool? IsAdvanced, long? ShowAdvanced) Config(XElement o) =>
        (ReqName(o, "object"), Long(o, "value", true), Long(o, "value_in_use", true), Bool(o, "is_advanced", true), Long(o, "show_advanced", true));

    private static FixSubject MaxServerMemory(XElement o)
    {
        var c = Config(o);
        return new MaxServerMemorySubject(c.Option, c.Value, c.InUse, c.IsAdvanced, c.ShowAdvanced, Long(o, "physical_mb", true), Long(o, "min_mb", true));
    }

    private static FixSubject OptimizeForAdHoc(XElement o)
    {
        var c = Config(o);
        return new OptimizeForAdHocSubject(c.Option, c.Value, c.InUse, c.IsAdvanced, c.ShowAdvanced, Long(o, "single_use_plans", false), Dec(o, "single_use_mb", false));
    }

    private static FixSubject BackupChecksumDefault(XElement o)
    {
        var c = Config(o);
        return new BackupChecksumDefaultSubject(c.Option, c.Value, c.InUse, c.IsAdvanced, c.ShowAdvanced, Long(o, "dbs_without_checksum", false));
    }

    private static FixSubject BackupCompressionDefault(XElement o)
    {
        var c = Config(o);
        return new BackupCompressionDefaultSubject(c.Option, c.Value, c.InUse, c.IsAdvanced, c.ShowAdvanced);
    }

    private static FixSubject FileAutogrowth(XElement o) =>
        new FileAutogrowthSubject(ReqName(o, "db"), ReqName(o, "object"), Bool(o, "is_log", true)!.Value, Dec(o, "size_mb", true),
            Bool(o, "percent_growth", true), Dec(o, "growth_pct", false), Dec(o, "growth_mb", false), Bool(o, "ifi", false), Bool(o, "is_encrypted", false));

    /// <summary>A size that may be EMPTY: the file has no row in that view (see the tempdb-files entry above). The
    /// attribute itself is required.</summary>
    private static decimal? SizeOrAbsent(XElement e, string name) => Req(e, name).Length == 0 ? null : Dec(e, name, true);

    private static FixSubject TempdbFiles(XElement o)
    {
        var files = o.Elements("f").Select(f => new TempdbDataFile(ReqName(f, "name"), ReqName(f, "path"),
            (int)Math.Min(int.MaxValue, Long(f, "file_id", true)!.Value), SizeOrAbsent(f, "size_mb"), SizeOrAbsent(f, "startup_mb"),
            Bool(f, "percent_growth", true)!.Value, Dec(f, "growth_mb", false), Dec(f, "growth_pct", false))).ToList();
        if (files.Count == 0) throw new OffenderFormatException("the tempdb-files offender names no data file (<f>)");
        return new TempdbFilesSubject(ReqName(o, "db"), Long(o, "cpu_count", false), Bool(o, "ifi", false), Bool(o, "is_encrypted", false), files);
    }

    private static FixSubject ForcedParameterization(XElement o)
    {
        var covered = Long(o, "qs_covered_days", false);
        return new ForcedParameterizationSubject(ReqName(o, "db"), Bool(o, "parameterization_forced", false), Opt(o, "qs_state"),
            Dec(o, "qs_history_days", false), covered is null ? null : (int)Math.Min(int.MaxValue, covered.Value),
            Long(o, "single_use_plans", false), Dec(o, "single_use_mb", false));
    }
}
