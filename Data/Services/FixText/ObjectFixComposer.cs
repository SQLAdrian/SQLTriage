/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SQLTriage.Data.Services.PlanProbe;

namespace SQLTriage.Data.Services.FixText;

/// <summary>
/// THE composer of per-object fix text (invariant I-1; see the block at the top of ObjectFix.cs). Static and pure: it
/// reads only the subject and the server traits, and it never runs anything (I-3). One template per
/// <see cref="FixClass"/>, in <see cref="Templates"/>; the census pins one subject type, one template and one
/// OffenderContract entry per class.
///
/// <para><b>Text rules.</b> Index DDL comes from <see cref="IndexDdl"/> (its I-1..I-3: no USE, a three-part target,
/// QUOTENAME semantics). Every other statement here follows the same three rules. Voice: meta dev/VOICE_GUIDE.md
/// (imperative, benefit first, no em-dash asides, straight quotes). No external links. No lab object names: the only
/// names in a fix come from the subject.</para>
///
/// <para><b>Sources.</b> The ideas behind the missing-index, statistics (NORECOMPUTE), heap forwarding, unused memory
/// grant and VLF fixes are adapted from the SQL Server First Responder Kit (sp_BlitzIndex checks 50, 43, 92;
/// sp_BlitzCache checks 14, 30; sp_Blitz's VLF and percent-growth checks; MIT, Copyright (c) 2022 Brent Ozar Unlimited).
/// No wording is reused: every sentence below is SQLTriage's own.</para>
/// </summary>
public static class ObjectFixComposer
{
    /// <summary>One class's template: the full fix, and the one-sentence summary alerts use (alerts get only this, F12).</summary>
    internal sealed record Template(
        FixClass Class,
        Func<FixSubject, ServerTraits, ObjectFixOutcome> Compose,
        Func<FixSubject, string> Summarize);

    /// <summary>THE table: one template per subject type, one subject type per class (FixTextInvariantCensusTests).</summary>
    internal static readonly IReadOnlyDictionary<Type, Template> Templates = new Dictionary<Type, Template>
    {
        [typeof(MissingIndexSubject)] = new(FixClass.MissingIndex, (s, t) => MissingIndex((MissingIndexSubject)s, t), s => MissingIndexSummary((MissingIndexSubject)s)),
        [typeof(ImplicitConversionSubject)] = new(FixClass.ImplicitConversion, (s, t) => ImplicitConversion((ImplicitConversionSubject)s), s => ImplicitConversionSummary((ImplicitConversionSubject)s)),
        [typeof(SpillSubject)] = new(FixClass.Spill, (s, t) => Spill((SpillSubject)s, t), s => SpillSummary((SpillSubject)s)),
        [typeof(MemoryGrantSubject)] = new(FixClass.MemoryGrant, (s, t) => MemoryGrant((MemoryGrantSubject)s, t), s => MemoryGrantSummary((MemoryGrantSubject)s)),
        [typeof(LogGrowthSubject)] = new(FixClass.LogGrowth, (s, t) => LogGrowth((LogGrowthSubject)s, t), s => LogGrowthSummary((LogGrowthSubject)s)),
        [typeof(StaleStatisticsSubject)] = new(FixClass.StaleStatistics, (s, t) => StaleStatistics((StaleStatisticsSubject)s), s => StaleStatisticsSummary((StaleStatisticsSubject)s)),
        [typeof(HeapForwardingSubject)] = new(FixClass.HeapForwarding, (s, t) => HeapForwarding((HeapForwardingSubject)s, t), s => HeapForwardingSummary((HeapForwardingSubject)s)),
        [typeof(MaxServerMemorySubject)] = new(FixClass.MaxServerMemory, (s, t) => MaxServerMemory((MaxServerMemorySubject)s), s => MaxServerMemorySummary((MaxServerMemorySubject)s)),
        [typeof(OptimizeForAdHocSubject)] = new(FixClass.OptimizeForAdHoc, (s, t) => OptimizeForAdHoc((OptimizeForAdHocSubject)s), s => OptimizeForAdHocSummary((OptimizeForAdHocSubject)s)),
        [typeof(BackupChecksumDefaultSubject)] = new(FixClass.BackupChecksumDefault, (s, t) => BackupChecksumDefault((BackupChecksumDefaultSubject)s, t), s => BackupChecksumDefaultSummary((BackupChecksumDefaultSubject)s)),
        [typeof(BackupCompressionDefaultSubject)] = new(FixClass.BackupCompressionDefault, (s, t) => BackupCompressionDefault((BackupCompressionDefaultSubject)s, t), s => BackupCompressionDefaultSummary((BackupCompressionDefaultSubject)s)),
        [typeof(FileAutogrowthSubject)] = new(FixClass.FileAutogrowth, (s, t) => FileAutogrowth((FileAutogrowthSubject)s, t), s => FileAutogrowthSummary((FileAutogrowthSubject)s)),
        [typeof(TempdbFilesSubject)] = new(FixClass.TempdbFiles, (s, t) => TempdbFiles((TempdbFilesSubject)s), s => TempdbFilesSummary((TempdbFilesSubject)s)),
        [typeof(ForcedParameterizationSubject)] = new(FixClass.ForcedParameterization, (s, t) => ForcedParameterization((ForcedParameterizationSubject)s), s => ForcedParameterizationSummary((ForcedParameterizationSubject)s)),
    };

    /// <summary>The fix for one named object, or the I-7 sentence saying why none is offered. Never throws.</summary>
    public static ObjectFixOutcome Compose(FixSubject subject, ServerTraits? traits = null)
    {
        if (subject is null) return ObjectFixOutcome.None("this finding", "no object was named");
        if (!Templates.TryGetValue(subject.GetType(), out var template))
            return ObjectFixOutcome.None(Label(subject), $"this SQLTriage version has no fix template for {subject.GetType().Name}");
        try { return template.Compose(subject, traits ?? ServerTraits.Unknown); }
        catch (Exception ex) { return ObjectFixOutcome.None(Label(subject), "the fix text could not be composed (" + SafeErrorText.ForResult(ex, null) + ")"); }
    }

    /// <summary>The one-sentence summary for an alert (no statement, no cost), or null when the subject cannot be named.</summary>
    public static string? Summarize(FixSubject subject)
    {
        if (subject is null || !Templates.TryGetValue(subject.GetType(), out var template)) return null;
        try { return template.Summarize(subject); }
        catch (Exception) { return null; }
    }

    // ───────── shared text ─────────

    /// <summary>The change-plan half of one fix (lane change-plan-1, R2): risk, disruption, edition note, pre-checks,
    /// rollback and verification, set per branch from the subject's own measured values (I2).</summary>
    private sealed record PlanFields(string Database, FixRisk Risk, FixDisruption Disruption, string? EditionNote,
        IReadOnlyList<FixPrecondition> Preconditions, string Rollback, FixRollbackKind RollbackKind, string Verify);

    private static ObjectFix Fix(FixClass c, FixKind kind, string target, string why, string statement, string summary, string cost, PlanFields p) =>
        new(c, kind, target, why, statement, summary, cost,
            p.Database, p.Risk, p.Disruption, p.EditionNote, p.Preconditions, p.Rollback, p.RollbackKind, p.Verify);

    private static FixPrecondition Pre(FixPreconditionKind kind, string database, string expected,
        string? schema = null, string? obj = null, string? name = null) =>
        new(kind, database, schema, obj, name, expected);

    /// <summary>The expected answer of the DatabaseOnlineReadWrite probe (ChangePlanProbes formats its read the same way).</summary>
    public const string OnlineReadWrite = "ONLINE, READ_WRITE";

    /// <summary>The expected answer of the EditionOffersOnline probe.</summary>
    public const string EditionOnlineExpected = "EngineEdition 3 or 8";

    /// <summary>The expected answer of the LogBackupRecent probe: a full backup exists, so BACKUP LOG can run.</summary>
    public const string FullBackupExists = "a full backup is recorded in msdb";

    /// <summary>The expected answer of the BackupFolderKnown probe.</summary>
    public const string BackupFolderExpected = "a backup folder from msdb or the instance default";

    /// <summary>The expected answer of CapturedValueStillCurrent for a percent growth whose value the audit did not read.</summary>
    public const string AnyPercentGrowth = "a percentage growth";

    /// <summary>The expected answer of the DatabasesPageVerifyChecksum probe (ChangePlanProbes formats its count the same way).</summary>
    public const string NoDatabaseWithoutChecksum = "0 databases without PAGE_VERIFY CHECKSUM";

    /// <summary>
    /// The classes whose CapturedValueStillCurrent Expected is a file growth written by <see cref="FormatGrowth"/>. The
    /// probe reads a fixed growth in KB, and ChangePlanProbes.Judge reformats it through FormatGrowth for exactly these
    /// classes: ONE list, here, never a second class test in the judge (lane change-plan-2, R8).
    /// </summary>
    public static readonly IReadOnlySet<FixClass> GrowthClasses = new HashSet<FixClass> { FixClass.LogGrowth, FixClass.FileAutogrowth };

    /// <summary>A value the plan cannot measure: a flagged blank, never a token and never "the captured value" (I2).</summary>
    public static string NotMeasured(string what) => "[not measured: " + what + "]";

    /// <summary>A file growth as the plan writes it: whole MB, or KB when under 1 MB (I2). The probe formats its read with this.</summary>
    public static string FormatGrowth(decimal mb) =>
        mb < 1m ? decimal.Round(mb * 1024m, 0).ToString("0", Inv) + " KB" : mb.ToString("0.##", Inv) + " MB";

    /// <summary>The DatabaseOnlineReadWrite pre-check every database-level fix carries.</summary>
    private static FixPrecondition DbOnline(string db) => Pre(FixPreconditionKind.DatabaseOnlineReadWrite, db, OnlineReadWrite);

    /// <summary>Disruption, edition note and pre-check for an index-class or rebuild statement, from the edition.</summary>
    private static (FixDisruption Disruption, string? Note, FixPrecondition? Pre) OnlineFacts(ServerTraits traits, bool online, string db, FixDisruption whenOffline)
    {
        if (online)
            return (FixDisruption.OnlineEditionLimited,
                "ONLINE = ON needs an edition that offers online index operations (Enterprise, Developer, Evaluation or Azure SQL Managed Instance).",
                Pre(FixPreconditionKind.EditionOffersOnline, db, EditionOnlineExpected));
        return (whenOffline, traits.EngineEdition == 0
            ? "The server's edition was not read, so the statement does not ask for ONLINE."
            : "This edition cannot run it online.", null);
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string N(long v) => v.ToString("N0", Inv);
    private static string N(decimal v) => v.ToString("0.##", Inv);

    /// <summary>[name] with QUOTENAME semantics, or null when the name cannot be quoted.</summary>
    private static string? Q(string? name) => IndexDdl.IsQuotable(name) ? IndexDdl.QuoteName(name!) : null;

    /// <summary>[db].[schema].[object], or null when a part is missing or cannot be quoted.</summary>
    private static string? Three(string db, string schema, string obj) =>
        Q(db) is { } d && Q(schema) is { } s && Q(obj) is { } o ? d + "." + s + "." + o : null;

    /// <summary>How the I-7 sentence names the object: quoted when it can be, the raw parts otherwise.</summary>
    internal static string Label(FixSubject s)
    {
        if (s is LogGrowthSubject lg) return "the log of " + (Q(lg.Database) ?? lg.Database);
        if (s is FileAutogrowthSubject fa) return "file " + (Q(fa.Object) ?? fa.Object) + " of " + (Q(fa.Database) ?? fa.Database);
        if (s is TempdbFilesSubject) return "the tempdb data files";
        if (s is ForcedParameterizationSubject fp) return "the parameterization of " + (Q(fp.Database) ?? fp.Database);
        return Three(s.Database, s.Schema, s.Object) ?? string.Join(".", new[] { s.Database, s.Schema, s.Object }.Where(p => !string.IsNullOrEmpty(p)));
    }

    private static string Columns(IEnumerable<string> names) => string.Join(", ", names.Select(n => Q(n) ?? n));

    /// <summary>The index cost, shared by the missing-index fix and the spill fix's index branch.</summary>
    private static string IndexCost(ServerTraits traits, bool online)
    {
        var build = "Building it reads and sorts the whole table and writes about the table's size to the log. ";
        var blocking = online
            ? "ONLINE = ON lets reads and writes continue while it builds, with short locks at the start and the end. "
            : traits.EngineEdition == 0
                ? "The server's edition was not read, so the statement does not ask for ONLINE: it blocks writes to the table until it finishes. "
                : "This edition cannot build it online, so it blocks writes to the table until it finishes. ";
        return build + blocking
            + "Every insert, update and delete on the table then maintains it. Check the table's existing indexes first: "
            + "widening one with the same leading columns costs less than adding another.";
    }

    /// <summary>How a query is named: the procedure or function as [db].[schema].[name], else an ad hoc statement in [db].</summary>
    private static string QueryName(string db, string schema, string obj, string queryLabel)
    {
        if (!string.IsNullOrWhiteSpace(obj) && !string.Equals(obj, "ad hoc", StringComparison.OrdinalIgnoreCase)
            && Three(db, schema, obj) is { } three)
            return three;
        if (!string.IsNullOrWhiteSpace(queryLabel) && !string.Equals(queryLabel, "ad hoc", StringComparison.OrdinalIgnoreCase))
            return (Q(db) ?? db) + " " + queryLabel;
        return "an ad hoc statement in " + (Q(db) ?? db);
    }

    /// <summary>The text with its first letter upper-cased, for a sentence that starts with a name.</summary>
    private static string Upper(string text) =>
        string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

    private static string StatementRef(string statementText) =>
        string.IsNullOrWhiteSpace(statementText) ? "the statement" : "the statement \"" + PlanProbeEvaluator.Snippet(statementText) + "\"";

    // ───────── missing index ─────────

    private static (List<string> Keys, List<string> Includes) IndexColumns(MissingIndexSubject s) =>
        (s.Columns.Where(c => c.Usage == IndexColumnUsage.Equality)
                  .Concat(s.Columns.Where(c => c.Usage == IndexColumnUsage.Inequality))
                  .Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList(),
         s.Columns.Where(c => c.Usage == IndexColumnUsage.Include).Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList());

    private static ObjectFixOutcome MissingIndex(MissingIndexSubject s, ServerTraits traits)
    {
        var (keys, includes) = IndexColumns(s);
        var built = IndexDdl.FormatCreateIndex(new IndexTarget(s.Database, s.Schema, s.Object), keys, includes, online: traits.OffersOnline);
        if (!built.Ok) return ObjectFixOutcome.None(Label(s), built.RefusalText!);
        var target = built.Script!.Target;
        var why = $"Lets the queries that filter {target} on {Columns(keys)} seek the table instead of scanning it.";
        if (s.Seeks is { } seeks && s.Impact is { } impact)
            why += $" Queries asked for it {N(seeks)} times, and SQL Server's improvement measure for it is {N(impact)}.";
        return ObjectFixOutcome.Of(Fix(FixClass.MissingIndex, FixKind.Sql, target, why, built.Script.Statement,
            MissingIndexSummary(s), IndexCost(traits, traits.OffersOnline), IndexPlan(s.Database, traits, built.Script)));
    }

    /// <summary>The plan fields of a CREATE INDEX (missing index, and the spill fix's index branch): the rollback is the
    /// DROP the builder wrote for the name it created (IndexDdl), never a second DROP string here (F7).</summary>
    private static PlanFields IndexPlan(string db, ServerTraits traits, IndexScript script)
    {
        var (disruption, note, online) = OnlineFacts(traits, traits.OffersOnline, db, FixDisruption.QuietPeriod);
        var pres = new List<FixPrecondition> { DbOnline(db) };
        if (online is not null) pres.Add(online);
        return new PlanFields(db, FixRisk.Low, disruption, note, pres, script.Rollback, FixRollbackKind.Statement,
            $"Confirm the index exists on {script.Target} (sys.indexes), then confirm the queries that asked for it now seek it "
            + "(sys.dm_db_index_usage_stats user_seeks rises) and the missing-index request for these columns is gone.");
    }

    private static string MissingIndexSummary(MissingIndexSubject s) =>
        $"Add the missing index on {Label(s)} keyed on {Columns(IndexColumns(s).Keys)}.";

    // ───────── implicit conversion ─────────

    private static ObjectFixOutcome ImplicitConversion(ImplicitConversionSubject s)
    {
        var table = Three(s.Database, s.Schema, s.Object);
        var col = Q(s.Column);
        if (table is null || col is null) return ObjectFixOutcome.None(Label(s), "the table or column name could not be read from the plan");
        var target = table + "." + col;
        var why = $"The query compares {target} as {s.ConvertedTo}, so SQL Server converts the column on every row and cannot seek its index.";
        var statement = s.DeclaredType is { Length: > 0 } declared
            ? $"In {s.QueryLabel}, declare the value compared with {col} as {declared}, the column's own type, so the comparison can seek. "
              + $"If the application cannot change, the alternative is to change the type of column {col} in {table} to {s.ConvertedTo}, keeping its NULL or NOT NULL setting."
            : $"In {s.QueryLabel}, declare the value compared with {col} with the column's own type instead of {s.ConvertedTo}, so the comparison can seek. "
              + $"If the application cannot change, the alternative is to change the type of column {col} in {table} to the query's type, keeping its NULL or NOT NULL setting.";
        var cost = "Changing the parameter's type costs nothing on the server. "
            + $"Changing the column instead rewrites every row of {table} and holds a schema-modification lock that blocks all access until it finishes. "
            + "Each index that uses the column must be dropped before the change and rebuilt after it.";
        return ObjectFixOutcome.Of(Fix(FixClass.ImplicitConversion, FixKind.Instruction, target, why, statement, ImplicitConversionSummary(s), cost,
            new PlanFields(s.Database, FixRisk.Medium, FixDisruption.Online, null, new[] { DbOnline(s.Database) },
                NoServerChange, FixRollbackKind.NoServerChange,
                $"After the application change, confirm the plan for {s.QueryLabel} no longer shows CONVERT_IMPLICIT on {target} and seeks its index.")));
    }

    /// <summary>The rollback of an instruction for the application owner: the plan changes nothing on the server.</summary>
    private const string NoServerChange =
        "No server change to undo: this is a change to the application or the query. Undo it there by deploying the previous version.";

    private static string ImplicitConversionSummary(ImplicitConversionSubject s) =>
        $"Pass the value compared with {Label(s)}.{Q(s.Column) ?? s.Column} as the column's own type.";

    // ───────── spill ─────────

    private static ObjectFixOutcome Spill(SpillSubject s, ServerTraits traits)
    {
        var query = QueryName(s.Database, s.Schema, s.Object, s.QueryLabel);
        var read = HintOverrideScriptService.ReadGrantPercentHint(s.StatementText, max: true, out var percent);
        if (read == HintOverrideScriptService.GrantHintRead.Unreadable)
            return ObjectFixOutcome.None(query, "the statement text could not be parsed to look for a MAX_GRANT_PERCENT hint");
        var spilled = s.Spills is { } n ? $" It spilled {N(n)} times." : "";

        if (read == HintOverrideScriptService.GrantHintRead.Found)
        {
            var v = N(percent!.Value);
            return ObjectFixOutcome.Of(Fix(FixClass.Spill, FixKind.Instruction, query,
                $"A MAX_GRANT_PERCENT = {v} hint caps this query's memory grant, so its sort or hash runs out of memory and spills to tempdb.{spilled}",
                $"Remove OPTION (MAX_GRANT_PERCENT = {v}) from {StatementRef(s.StatementText)} in {query}, or raise the value, so the query can take the memory it needs.",
                SpillSummary(s),
                "Removing the hint costs nothing to deploy. The query can then take a larger grant, and other queries wait for that memory when it is short. "
                + "On an instance with little query memory it can still spill: then index the columns it sorts by.",
                new PlanFields(s.Database, FixRisk.Low, FixDisruption.Online, null, new[] { DbOnline(s.Database) },
                    NoServerChange, FixRollbackKind.NoServerChange,
                    $"After the application change, confirm the statement no longer carries the hint and its spills stop growing "
                    + $"(sys.dm_exec_query_stats total_spills, {s.Spills?.ToString("N0", Inv) ?? NotMeasured("the spill count")} when the audit read it).")));
        }

        var cols = s.SortColumns;
        if (cols.Count == 0)
            return ObjectFixOutcome.None(query, "no MAX_GRANT_PERCENT hint is in the statement text, and the plan's sort columns were not read");
        var first = cols[0];
        bool OneTable(SortColumn c) =>
            string.Equals(c.Database, first.Database, StringComparison.Ordinal) && string.Equals(c.Schema, first.Schema, StringComparison.Ordinal)
            && string.Equals(c.Table, first.Table, StringComparison.Ordinal);
        if (!cols.All(OneTable))
            return ObjectFixOutcome.None(query, "no MAX_GRANT_PERCENT hint is in the statement text, and the plan's sort columns do not all belong to one table");
        if (cols.Any(c => c.Ascending) && cols.Any(c => !c.Ascending))
            return ObjectFixOutcome.None(query, "no MAX_GRANT_PERCENT hint is in the statement text, and the sort mixes ascending and descending columns");

        var keys = cols.Select(c => c.Column).Distinct(StringComparer.Ordinal).ToList();
        var built = IndexDdl.FormatCreateIndex(new IndexTarget(first.Database, first.Schema, first.Table), keys, null, online: traits.OffersOnline);
        if (!built.Ok) return ObjectFixOutcome.None(query, built.RefusalText!);
        return ObjectFixOutcome.Of(Fix(FixClass.Spill, FixKind.Sql, built.Script!.Target,
            $"No MAX_GRANT_PERCENT hint is in the statement text. An index in the order {query} sorts by ({Columns(keys)}) hands it the rows already sorted, so the optimizer can skip the sort that spills.{spilled}",
            built.Script.Statement,
            SpillSummary(s),
            IndexCost(traits, traits.OffersOnline),
            IndexPlan(first.Database, traits, built.Script)));
    }

    private static string SpillSummary(SpillSubject s) =>
        $"Stop {QueryName(s.Database, s.Schema, s.Object, s.QueryLabel)} spilling to tempdb: remove its MAX_GRANT_PERCENT hint, or index the columns it sorts by.";

    // ───────── memory grant ─────────

    /// <summary>
    /// The Resource Governor value rule: the new REQUEST_MAX_MEMORY_GRANT_PERCENT is the group's current cap times the
    /// share of its grant the query used, rounded up to a whole percent, and never below 5. The largest unused grant then
    /// no longer fits under the cap, and the memory it used still does. When that is not lower than the current cap, a
    /// lower cap would starve the query, and no statement is offered.
    /// </summary>
    internal static int? GrantCap(decimal currentCap, long grantKb, long usedKb)
    {
        if (grantKb <= 0 || usedKb < 0 || currentCap <= 0) return null;
        var v = (int)Math.Ceiling(currentCap * usedKb / grantKb);
        return Math.Max(5, v);
    }

    private static ObjectFixOutcome MemoryGrant(MemoryGrantSubject s, ServerTraits traits)
    {
        var query = QueryName(s.Database, s.Schema, s.Object, s.QueryLabel);
        // F13: honesty about WHICH grant this is.
        var who = s.Waiting ? "a query waiting for a memory grant now" : "the largest unused grant in the plan cache";
        var used = s.GrantKb is { } g && s.UsedKb is { } u ? $" ({N(u)} KB used of a {N(g)} KB grant)" : "";
        var read = HintOverrideScriptService.ReadGrantPercentHint(s.StatementText, max: false, out var percent);
        if (read == HintOverrideScriptService.GrantHintRead.Unreadable)
            return ObjectFixOutcome.None(query, "the statement text could not be parsed to look for a MIN_GRANT_PERCENT hint");

        if (read == HintOverrideScriptService.GrantHintRead.Found)
        {
            var v = N(percent!.Value);
            return ObjectFixOutcome.Of(Fix(FixClass.MemoryGrant, FixKind.Instruction, query,
                $"{Upper(query)} is {who}{used}. Its MIN_GRANT_PERCENT = {v} hint makes SQL Server reserve at least that share of memory for it, used or not.",
                $"Remove OPTION (MIN_GRANT_PERCENT = {v}) from {StatementRef(s.StatementText)} in {query} so it asks only for the memory it uses.",
                MemoryGrantSummary(s),
                "Removing the hint costs nothing to deploy. The query then gets the grant the optimizer estimates, which can be smaller than the floor it had. "
                + "If that estimate is too low the query spills to tempdb instead, so check its spills after the change.",
                new PlanFields(s.Database, FixRisk.Medium, FixDisruption.Online, null, new[] { DbOnline(s.Database) },
                    NoServerChange, FixRollbackKind.NoServerChange,
                    $"After the application change, confirm the statement no longer carries the hint, its granted memory falls toward what it uses "
                    + "(sys.dm_exec_query_stats last_grant_kb and last_used_grant_kb), and it does not start to spill.")));
        }

        if (!traits.OffersResourceGovernor)
            return ObjectFixOutcome.None(query, traits.EngineEdition == 0
                ? "no MIN_GRANT_PERCENT hint is in the statement text, and the server's edition was not read, so no Resource Governor change is offered"
                : "no MIN_GRANT_PERCENT hint is in the statement text, and this server's edition does not offer Resource Governor");
        if (string.IsNullOrWhiteSpace(s.WorkloadGroup) || s.GroupCapPercent is null || Q(s.WorkloadGroup) is not { } group)
            return ObjectFixOutcome.None(query, "no MIN_GRANT_PERCENT hint is in the statement text, and the query's workload group and its grant cap were not read");
        if (s.Waiting && s.UsedKb is null)
            return ObjectFixOutcome.None(query, "no MIN_GRANT_PERCENT hint is in the statement text, and it is still waiting for its grant, so the memory it would use is not known and no cap is computed");
        if (s.GrantKb is not { } grantKb || s.UsedKb is not { } usedKb || GrantCap(s.GroupCapPercent.Value, grantKb, usedKb) is not { } cap)
            return ObjectFixOutcome.None(query, "the grant and the memory it used were not read, so no cap can be computed");
        var current = s.GroupCapPercent.Value;
        if (cap >= current)
            return ObjectFixOutcome.None(query, $"it used {N(usedKb)} KB of a {N(grantKb)} KB grant, so a cap below {N(current)}% would starve it");

        // F6: say first that RECONFIGURE turns Resource Governor ON when it is off, and what a later DISABLE resets.
        var rgState = traits.RgEnabled switch
        {
            false => "Resource Governor is off on this instance (is_enabled = 0): RECONFIGURE turns it ON for the whole instance, and a later DISABLE resets every pool and group to defaults. ",
            true => "Resource Governor is on, so RECONFIGURE applies the new cap at once. ",
            null => "When Resource Governor is off (is_enabled = 0), RECONFIGURE turns it ON for the whole instance, and a later DISABLE resets every pool and group to defaults. ",
        };
        var statement = $"ALTER WORKLOAD GROUP {group} WITH (REQUEST_MAX_MEMORY_GRANT_PERCENT = {cap.ToString(Inv)});\nALTER RESOURCE GOVERNOR RECONFIGURE;";
        return ObjectFixOutcome.Of(Fix(FixClass.MemoryGrant, FixKind.Sql, "workload group " + group,
            $"{Upper(query)} is {who}{used}. No MIN_GRANT_PERCENT hint is in the statement text, so the cap of its workload group {group} decides how much memory it can reserve.",
            statement,
            MemoryGrantSummary(s),
            rgState
            + $"The cap applies to every query in {group}. A grant hint is a percent of this cap, so a lower cap also lowers any hinted floor. "
            + $"The new cap is the current {N(current)}% times the share of its grant the query used, rounded up, and never below 5%.",
            MemoryGrantPlan(s.WorkloadGroup!, group, current, cap, traits)));
    }

    /// <summary>The Resource Governor branch's plan fields: the rollback restores the cap measured on this server, and
    /// turns Resource Governor back off when the audit read it as off; when that was not read, a flagged blank says so.</summary>
    private static PlanFields MemoryGrantPlan(string rawGroup, string group, decimal current, int cap, ServerTraits traits)
    {
        var lines = new List<string>
        {
            $"ALTER WORKLOAD GROUP {group} WITH (REQUEST_MAX_MEMORY_GRANT_PERCENT = {N(current)});",
            "ALTER RESOURCE GOVERNOR RECONFIGURE;",
        };
        switch (traits.RgEnabled)
        {
            case false:
                lines.Add("-- Resource Governor was off (is_enabled = 0) when the audit ran: turn it off again.");
                lines.Add("ALTER RESOURCE GOVERNOR DISABLE;");
                break;
            case null:
                lines.Add("-- Resource Governor before the change: " + NotMeasured("the audit did not read is_enabled. If sys.resource_governor_configuration showed is_enabled = 0 before the change, also run ALTER RESOURCE GOVERNOR DISABLE"));
                break;
        }
        return new PlanFields("", traits.RgEnabled == true ? FixRisk.Medium : FixRisk.High, FixDisruption.Online, null,
            new[] { Pre(FixPreconditionKind.CapturedValueStillCurrent, "", N(current) + "%", name: rawGroup) },
            string.Join("\n", lines), FixRollbackKind.Statement,
            $"Confirm sys.resource_governor_workload_groups shows request_max_memory_grant_percent = {cap.ToString(Inv)} for {group} "
            + "and sys.dm_resource_governor_configuration shows is_reconfiguration_pending = 0.");
    }

    private static string MemoryGrantSummary(MemoryGrantSubject s) =>
        $"Cut the memory {QueryName(s.Database, s.Schema, s.Object, s.QueryLabel)} reserves and does not use: remove its MIN_GRANT_PERCENT hint, or lower its workload group's grant cap.";

    // ───────── log growth / VLFs ─────────

    /// <summary>
    /// The growth rule: a fixed growth in MB, never a percent: 64 MB for a log of 1 GB or less, else 512 MB. The regrow
    /// size is today's size rounded up to a whole number of growth steps, so the workload keeps the room it already used.
    /// The facts behind it are BELIEVE (Microsoft Learn, not re-measured here):
    /// - the VLF count per growth (64 MB or less: 1 VLF on SQL Server 2022 and later; up to 1 GB: 8; larger: 16), from
    ///   https://learn.microsoft.com/sql/relational-databases/sql-server-transaction-log-architecture-and-management-guide
    /// - log growths up to 64 MB use instant file initialization on SQL Server 2022 and later; any other log growth is
    ///   zero-filled, from https://learn.microsoft.com/sql/relational-databases/databases/database-instant-file-initialization
    /// - a shrink releases space and writes no zeros (same pages).
    /// </summary>
    internal static (decimal SizeMb, int GrowthMb) LogSizes(decimal currentSizeMb)
    {
        var growth = GrowthStepMb(currentSizeMb);
        var steps = Math.Max(1m, Math.Ceiling(currentSizeMb / growth));
        return (steps * growth, growth);
    }

    /// <summary>
    /// THE fixed growth step, for a log (LogGrowth, FileAutogrowth) and a data file (FileAutogrowth) alike: 64 MB for a
    /// file of 1 GB or less, else 512 MB. SQLTriage's own rule, stated once so the two log templates never disagree. Its
    /// basis is BELIEVE (Microsoft Learn, not re-measured here): a fixed growth rather than a percent, because a percent
    /// growth gets larger with every growth ("Considerations for the autogrow and autoshrink settings in SQL Server");
    /// and the log facts in <see cref="LogSizes"/>'s comment (64 MB or less = 1 VLF and instant file initialization on
    /// SQL Server 2022 and later).
    /// </summary>
    internal static int GrowthStepMb(decimal currentSizeMb) => currentSizeMb <= 1024m ? 64 : 512;

    /// <summary>
    /// THE instant file initialization sentence (lane change-plan-2, R8), used by LogGrowth and FileAutogrowth. Log
    /// growths of 64 MB or less use IFI on SQL Server 2022 and later whatever the service account holds; every other log
    /// growth is zero-filled. A DATA file growth uses IFI only when instant_file_initialization_enabled = Y and the
    /// database is not TDE-encrypted. Source (BELIEVE, Microsoft Learn "Database instant file initialization"; the
    /// 2026-10-16 critic read it): log autogrowth up to 64 MB benefits from IFI on SQL Server 2022 without the
    /// SE_MANAGE_VOLUME_NAME privilege, and TDE prevents data-file IFI but not that log case.
    /// <paramref name="what"/> names the growth ("The regrow to 832 MB"); <paramref name="db"/> is quoted.
    /// </summary>
    internal static string ZeroFill(string what, string db, bool isLog, bool? ifi, bool? encrypted)
    {
        var zero = $"{what} zero-fills the new space and holds up writes to {db} while it does";
        if (isLog) return zero + ", except " + LogIfiGrowths + ", which use instant file initialization.";
        if (encrypted == true) return zero + ": the database is TDE-encrypted, which rules out instant file initialization for data files.";
        if (ifi == true && encrypted == false)
            return $"{what} uses instant file initialization (instant_file_initialization_enabled = Y and the database is not TDE-encrypted), so it does not zero-fill the new space.";
        if (ifi == false) return zero + ": the service account does not hold instant file initialization (instant_file_initialization_enabled = N).";
        return zero + ", unless the service account holds instant file initialization and the database is not TDE-encrypted; "
            + (ifi is null ? "the audit did not read instant_file_initialization_enabled." : "the audit did not read is_encrypted.");
    }

    /// <summary>The log growths that use instant file initialization (see <see cref="ZeroFill"/>).</summary>
    private const string LogIfiGrowths = "growths of 64 MB or less on SQL Server 2022 and later";

    private static readonly HashSet<string> ShrinkableReuseWaits =
        new(StringComparer.OrdinalIgnoreCase) { "NOTHING", "LOG_BACKUP", "CHECKPOINT" };

    private static ObjectFixOutcome LogGrowth(LogGrowthSubject s, ServerTraits traits)
    {
        var label = Label(s);
        if (Q(s.Database) is not { } db) return ObjectFixOutcome.None(label, "the database name cannot be quoted");
        if (string.IsNullOrWhiteSpace(s.LogFile) || !IndexDdl.IsQuotable(s.LogFile))
            return ObjectFixOutcome.None(label, "the log file's logical name was not read");
        if (s.SizeMb is not { } size) return ObjectFixOutcome.None(label, "the log file's size was not read");
        if (string.IsNullOrWhiteSpace(s.Recovery)) return ObjectFixOutcome.None(label, "the recovery model was not read");
        if (s.ReuseWait is { Length: > 0 } wait && !ShrinkableReuseWaits.Contains(wait))
            return ObjectFixOutcome.None(label, $"log_reuse_wait_desc is {wait}, so the log cannot shrink until that clears");

        var simple = string.Equals(s.Recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase);
        var (regrow, growth) = LogSizes(size);
        var inner = s.LogFile!.Replace("'", "''''", StringComparison.Ordinal);   // inside N'...' inside N'...'
        var plain = s.LogFile!.Replace("'", "''", StringComparison.Ordinal);
        var lines = new List<string>();
        if (!simple) lines.Add($"BACKUP LOG {db} TO DISK = N'<backup_path>';");
        lines.Add($"EXEC {db}.sys.sp_executesql N'DBCC SHRINKFILE (N''{inner}'', 1);';");
        lines.Add($"ALTER DATABASE {db} MODIFY FILE (NAME = N'{plain}', SIZE = {SqlSizeLiteral(regrow)}, FILEGROWTH = {SqlSizeLiteral(growth)});");

        // Contract: growth_mb is sent ONLY for a fixed growth; a percent growth carries the flag alone.
        var growthNow = s.PercentGrowth == true
            ? (s.GrowthMb is { } pct ? $", and its log grows by {N(pct)}% at a time" : ", and its log grows by a percentage of its size")
            : s.GrowthMb is { } mb ? $", and its log grows {N(mb)} MB at a time" : "";
        var vlfs = s.Vlfs is { } n ? $"{N(n)} virtual log files (VLFs)" : "many virtual log files (VLFs)";
        var why = $"The log of {db} holds {vlfs}{growthNow}. Many small VLFs slow startup, restores and log backups; a shrink and one regrow leave a few large ones.";
        var cost = (simple
                ? ""
                : "The log backup reads the active log and needs room for it at <backup_path>. Keep that file with your other log backups: it joins the log backup chain, and a point-in-time restore needs it. Switching to SIMPLE recovery instead skips the backup and breaks the log backup chain until the next full backup. ")
            + "The shrink writes no zeros. " + ZeroFill($"The regrow to {N(regrow)} MB", db, isLog: true, ifi: null, encrypted: null) + " "
            + $"Growth is set to a fixed {growth.ToString(Inv)} MB, never a percent: on SQL Server 2022 and later a growth of 64 MB or less adds 1 VLF, up to 1 GB adds 8, and larger adds 16. "
            + "If the shrink cannot free the end of the log, run it again after the next log backup.";
        return ObjectFixOutcome.Of(Fix(FixClass.LogGrowth, FixKind.Sql, db + " log file " + (Q(s.LogFile) ?? s.LogFile), why,
            string.Join("\n", lines), LogGrowthSummary(s), cost, LogGrowthPlan(s, db, plain, simple, growth)));
    }

    /// <summary>
    /// The log fix's plan fields. The rollback sets FILEGROWTH back to the growth the audit read (I2): the fixed value
    /// from <see cref="LogGrowthSubject.GrowthMb"/> (KB under 1 MB); for a percent growth the offenders contract carries
    /// no value (OffenderContract: growth_mb is sent ONLY for a fixed growth), so the rollback says so and the
    /// CapturedValueStillCurrent pre-check reads the current value live. The BACKUP LOG joins the chain and is kept.
    /// </summary>
    private static PlanFields LogGrowthPlan(LogGrowthSubject s, string db, string plainFile, bool simple, int newGrowth)
    {
        string expected, rollback;
        if (s.PercentGrowth == true)
        {
            expected = s.GrowthMb is { } pct ? N(pct) + "%" : AnyPercentGrowth;
            rollback = s.GrowthMb is { } p2
                ? $"ALTER DATABASE {db} MODIFY FILE (NAME = N'{plainFile}', FILEGROWTH = {N(p2)}%);"
                : $"-- Set FILEGROWTH of N'{plainFile}' in {db} back to its previous percentage (not read by the audit: check sys.master_files.growth before the change).";
        }
        else if (s.GrowthMb is { } mb)
        {
            expected = FormatGrowth(mb);
            rollback = $"-- The audit read a fixed growth of {FormatGrowth(mb)}.\nALTER DATABASE {db} MODIFY FILE (NAME = N'{plainFile}', FILEGROWTH = {SqlSizeLiteral(mb)});";
        }
        else
        {
            expected = NotMeasured("the growth setting");
            rollback = $"-- Set FILEGROWTH of N'{plainFile}' in {db} back to " + NotMeasured("the audit did not read the growth setting: check sys.master_files.growth before the change") + ".";
        }
        var size = s.SizeMb is { } sz ? N(sz) + " MB" : NotMeasured("the size");
        rollback += $"\n-- The shrink and the regrow are not reversed: the file was {size} before and keeps the new size."
            + (simple ? "" : "\n-- The log backup is kept, not reversed: it joins the log backup chain.");

        var pres = new List<FixPrecondition>
        {
            DbOnline(s.Database),
            Pre(FixPreconditionKind.CapturedValueStillCurrent, s.Database, expected, name: s.LogFile),
        };
        if (!simple)
        {
            pres.Add(Pre(FixPreconditionKind.LogBackupRecent, s.Database, FullBackupExists));
            pres.Add(Pre(FixPreconditionKind.BackupFolderKnown, s.Database, BackupFolderExpected));
        }
        var vlfs = s.Vlfs is { } n ? N(n) : NotMeasured("the VLF count");
        return new PlanFields(s.Database, simple ? FixRisk.Low : FixRisk.Medium, FixDisruption.QuietPeriod, null, pres,
            rollback, FixRollbackKind.Statement,
            $"Confirm sys.dm_db_log_info for {db} returns far fewer rows than the {vlfs} VLFs the audit read, and sys.master_files shows "
            + $"the log growing a fixed {newGrowth.ToString(Inv)} MB (is_percent_growth = 0).");
    }

    private static string LogGrowthSummary(LogGrowthSubject s)
    {
        var db = Q(s.Database) ?? s.Database;
        var file = Q(s.LogFile) is { } f ? "log file " + f : "log file";
        if (string.Equals(s.Recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase))
            return $"In a quiet window, shrink the {file} of {db}, then regrow it to a fixed size with a fixed autogrowth in MB.";
        // The alert path reads no recovery model: never tell a SIMPLE database to back up its log (gate L2, 2026-10-14).
        if (string.IsNullOrWhiteSpace(s.Recovery))
            return $"In a quiet window, back up the log of {db} first if it uses FULL or BULK_LOGGED recovery, then shrink its {file} and regrow it to a fixed size with a fixed autogrowth in MB.";
        return $"In a quiet window, back up the log of {db}, shrink its {file}, then regrow it to a fixed size with a fixed autogrowth in MB.";
    }

    // ───────── stale statistics ─────────

    private static ObjectFixOutcome StaleStatistics(StaleStatisticsSubject s)
    {
        var built = IndexDdl.FormatUpdateStatistics(new IndexTarget(s.Database, s.Schema, s.Object), s.Statistic, fullScan: true);
        if (!built.Ok) return ObjectFixOutcome.None(Label(s), built.RefusalText!);
        var table = built.Script!.Target;
        var stat = Q(s.Statistic)!;
        var changes = s.ModificationCounter is { } m ? $"has seen {N(m)} row changes since it was last updated" : "is out of date";
        var when = string.IsNullOrWhiteSpace(s.LastUpdated) ? "" : $" ({s.LastUpdated})";
        var why = $"Statistic {stat} on {table} {changes}{when}, so the optimizer plans from old row counts.";
        if (s.NoRecompute) why += " It is set to NORECOMPUTE, so SQL Server never updates it on its own.";
        var rows = s.Rows is { } r ? $"all {N(r)} rows of {table}" : $"every row of {table}";
        var cost = $"It reads {rows}, so it runs about as long as a full scan of the table. Plans that use the statistic recompile on their next run.";
        if (s.NoRecompute) cost += " The statement does not repeat NORECOMPUTE, so it also turns automatic updates back on for this statistic.";
        var rollback = built.Script.Rollback;
        var pres = new List<FixPrecondition> { DbOnline(s.Database) };
        if (s.NoRecompute)
        {
            var again = IndexDdl.FormatUpdateStatistics(new IndexTarget(s.Database, s.Schema, s.Object), s.Statistic, fullScan: true, noRecompute: true);
            if (again.Ok) rollback += $" The audit read NORECOMPUTE on {stat}; to set it again after the update, run {again.Script!.Statement}";
            pres.Add(Pre(FixPreconditionKind.CapturedValueStillCurrent, s.Database, NoRecomputeOn, s.Schema, s.Object, s.Statistic));
        }
        var counter = s.ModificationCounter is { } mc ? N(mc) : NotMeasured("the modification counter");
        return ObjectFixOutcome.Of(Fix(FixClass.StaleStatistics, FixKind.Sql, table + " statistic " + stat, why, built.Script.Statement,
            StaleStatisticsSummary(s), cost,
            new PlanFields(s.Database, FixRisk.Low, FixDisruption.Online, null, pres, rollback, FixRollbackKind.NotReversible,
                $"Confirm sys.dm_db_stats_properties for {stat} on {table} shows last_updated after the change and a modification_counter "
                + $"near 0 (the audit read {counter}).")));
    }

    /// <summary>The CapturedValueStillCurrent answer for a statistic set to NORECOMPUTE (ChangePlanProbes reads no_recompute).</summary>
    public const string NoRecomputeOn = "NORECOMPUTE on";

    /// <summary>The same probe's answer when the statistic updates automatically.</summary>
    public const string NoRecomputeOff = "NORECOMPUTE off";

    private static string StaleStatisticsSummary(StaleStatisticsSubject s) =>
        $"Update statistic {Q(s.Statistic) ?? s.Statistic} on {Label(s)} with a full scan.";

    // ───────── heap forwarding ─────────

    private static ObjectFixOutcome HeapForwarding(HeapForwardingSubject s, ServerTraits traits)
    {
        if (Three(s.Database, s.Schema, s.Object) is not { } table)
            return ObjectFixOutcome.None(Label(s), "the database, schema or table name was not read or cannot be quoted");
        var online = traits.OffersOnline;
        var statement = $"ALTER TABLE {table} REBUILD{(online ? " WITH (ONLINE = ON)" : "")};";
        var fwd = s.ForwardedRecords is { } f ? $"{N(f)} forwarded records" : "forwarded records";
        var why = $"{table} is a heap with {fwd}: a scan reads an extra page for each one. A rebuild puts every row back in place.";
        var pages = s.Pages is { } p ? $" ({N(p)} pages)" : "";
        var nc = s.NonclusteredIndexes switch
        {
            null => "rebuilds every nonclustered index on it",
            0 => "has no nonclustered index to rebuild",
            1 => "rebuilds its 1 nonclustered index",
            var k => $"rebuilds all {k.Value.ToString(Inv)} of its nonclustered indexes",
        };
        var cost = $"It rewrites the whole table{pages}, writes about that much to the log, and {nc}. "
            + (online
                ? "ONLINE = ON lets reads and writes continue, with short locks at the start and the end. "
                : traits.EngineEdition == 0
                    ? "The server's edition was not read, so the statement does not ask for ONLINE: it holds a schema-modification lock that blocks all access until it finishes. "
                    : "This edition cannot rebuild online, so it holds a schema-modification lock that blocks all access until it finishes. ")
            + "Forwarding comes back if updates keep growing variable-length rows. The lasting fix is a clustered index on a key the DBA chooses.";
        var (disruption, note, onlinePre) = OnlineFacts(traits, online, s.Database, FixDisruption.Offline);
        var pres = new List<FixPrecondition> { DbOnline(s.Database) };
        if (onlinePre is not null) pres.Add(onlinePre);
        return ObjectFixOutcome.Of(Fix(FixClass.HeapForwarding, FixKind.Sql, table, why, statement, HeapForwardingSummary(s), cost,
            new PlanFields(s.Database, FixRisk.Medium, disruption, note, pres,
                IndexDdlGuardrails.FormatRollback(IndexDdlOperation.Rebuild), FixRollbackKind.NotReversible,
                $"Confirm sys.dm_db_index_physical_stats for {table} (index_id 0, DETAILED) shows forwarded_record_count 0; the audit read "
                + (s.ForwardedRecords is { } fr ? N(fr) : NotMeasured("the forwarded record count")) + ".")));
    }

    private static string HeapForwardingSummary(HeapForwardingSubject s) =>
        $"Rebuild heap {Label(s)} to remove its forwarded records.";

    // ───────── instance configuration (lane change-plan-2-config-fix-templates, 2026-10-16, Stage A) ─────────

    /// <summary>
    /// THE option names of the sp_configure classes (R5): the ONE composer method that holds an sp_configure option
    /// name. Each is admitted through <see cref="SpConfigureOptionNames.TryExact"/> and comes back in the engine's own
    /// spelling (predicate (a) of that type's invariant; census SpConfigureNameCensusTests reads this method's
    /// [SpConfigureSite] mark). Throws for a class that is not an sp_configure class (Compose turns a throw
    /// into the I-7 sentence).
    /// </summary>
    [SpConfigureSite(SpConfigureSiteKind.Exact, SpConfigureSiteProfile.Both, "the composer's option names, each admitted by TryExact and written in the engine's spelling")]
    internal static (string Option, string ShowAdvanced) ConfigOptionOf(FixClass cls)
    {
        var raw = cls switch
        {
            FixClass.MaxServerMemory => "max server memory (MB)",
            FixClass.OptimizeForAdHoc => "optimize for ad hoc workloads",
            FixClass.BackupChecksumDefault => "backup checksum default",
            FixClass.BackupCompressionDefault => "backup compression default",
            _ => throw new ArgumentOutOfRangeException(nameof(cls), cls, "not an sp_configure class"),
        };
        if (!SpConfigureOptionNames.TryExact(raw, out var option) || !SpConfigureOptionNames.TryExact("show advanced options", out var sao))
            throw new InvalidOperationException("an option name is not a known sp_configure option");
        return (option, sao);
    }

    /// <summary>
    /// THE sp_configure statement writer (R5): every configuration statement AND rollback the composer emits is written
    /// here, from names <see cref="ConfigOptionOf"/> admitted. When <paramref name="raiseFrom"/> is set (the option is
    /// advanced and 'show advanced options' read 0), it raises that option first and puts it back to the value read LAST
    /// (the order RawDiagnosticsSettingGuard.Plan uses). Each change is followed by RECONFIGURE, which an advanced option
    /// needs before it can be set.
    /// </summary>
    [SpConfigureSite(SpConfigureSiteKind.Downstream, SpConfigureSiteProfile.Both, "writes sp_configure statements and rollbacks from names ConfigOptionOf admitted, never a name from a check or a subject", Gate = "SQLTriage.Data.Services.FixText.ObjectFixComposer.ConfigOptionOf")]
    private static string SpConfigureScript(string option, long value, string sao, long? raiseFrom)
    {
        static string Set(string name, long v) => $"EXEC sys.sp_configure N'{name}', {v.ToString(Inv)};\nRECONFIGURE;";
        var lines = new List<string>();
        if (raiseFrom is not null) lines.Add(Set(sao, 1));
        lines.Add(Set(option, value));
        if (raiseFrom is { } back) lines.Add(Set(sao, back));
        return string.Join("\n", lines);
    }

    /// <summary>Why an sp_configure subject cannot be composed (the shared facts), or null when they are all read.</summary>
    private static string? ConfigGap(ConfigOptionSubject s, string option, string sao)
    {
        if (s.Value is null || s.InUse is null) return $"the configured value and value_in_use of '{option}' were not read";
        if (s.Value != s.InUse)
            return $"'{option}' has a change waiting for RECONFIGURE (value {s.Value.Value.ToString(Inv)}, value_in_use {s.InUse.Value.ToString(Inv)}): settle it before planning another";
        if (s.IsAdvanced is null) return $"whether '{option}' is an advanced option (is_advanced) was not read";
        if (s.IsAdvanced == true && s.ShowAdvanced is null) return $"'{sao}' was not read, and '{option}' is an advanced option";
        return null;
    }

    /// <summary>
    /// The shared fix of the four sp_configure classes: the statement and rollback from <see cref="SpConfigureScript"/>,
    /// the captured-value pre-checks (the option's configured value, and 'show advanced options' when it is raised), and
    /// the verification. The rollback restores the CONFIGURED value the audit read (sys.configurations.value); Verify
    /// reads value_in_use (R6). All four options are dynamic: Online (R7).
    /// </summary>
    private static ObjectFixOutcome ConfigFix(ConfigOptionSubject s, string option, string sao, long newValue, string why, string summary,
        string cost, FixRisk risk, string? editionNote, params FixPrecondition[] extra)
    {
        var before = s.Value!.Value;
        long? raiseFrom = s.IsAdvanced == true && s.ShowAdvanced == 0 ? 0 : null;
        var statement = SpConfigureScript(option, newValue, sao, raiseFrom);
        var rollback = $"-- The audit read '{option}' = {before.ToString(Inv)} (configured value).\n" + SpConfigureScript(option, before, sao, raiseFrom);
        var pres = new List<FixPrecondition> { Pre(FixPreconditionKind.CapturedValueStillCurrent, "", before.ToString(Inv), name: option) };
        if (raiseFrom is { } r) pres.Add(Pre(FixPreconditionKind.CapturedValueStillCurrent, "", r.ToString(Inv), name: sao));
        pres.AddRange(extra);
        var tail = (raiseFrom is null
                ? ""
                : $"'{option}' is an advanced option and '{sao}' is 0 on this server, so the statement raises it for the change and puts it back to 0 at the end. ")
            + "RECONFIGURE also installs any other option that is changed and not yet installed: check sys.configurations for a row whose value differs from value_in_use first.";
        var verify = $"Confirm sys.configurations shows value_in_use = {newValue.ToString(Inv)} for '{option}'"
            + (raiseFrom is { } v ? $", and value_in_use = {v.ToString(Inv)} for '{sao}'" : "") + ".";
        return ObjectFixOutcome.Of(Fix(s.Class, FixKind.Sql, "server option '" + option + "'", why, statement, summary, cost + " " + tail,
            new PlanFields("", risk, FixDisruption.Online, editionNote, pres, rollback, FixRollbackKind.Statement, verify)));
    }

    // max server memory

    private static ObjectFixOutcome MaxServerMemory(MaxServerMemorySubject s)
    {
        var (option, sao) = ConfigOptionOf(FixClass.MaxServerMemory);
        var label = "'" + option + "'";
        if (ConfigGap(s, option, sao) is { } gap) return ObjectFixOutcome.None(label, gap);
        if (s.PhysicalMb is not { } physical) return ObjectFixOutcome.None(label, "the host's physical memory was not read");
        if (ServerSizing.MaxServerMemoryMb((int)Math.Min(int.MaxValue, physical)) is not { } cap)
            return ObjectFixOutcome.None(label, $"the host has {N(physical)} MB of memory, under the 4,096 MB the formula needs to leave the operating system its share");
        var current = s.Value!.Value;
        if (current <= cap)
            return ObjectFixOutcome.None(label, $"it is {N(current)} MB, at or below the {N((long)cap)} MB this host's {N(physical)} MB of memory gives");
        if (s.MinMb is not { } min) return ObjectFixOutcome.None(label, "min server memory (MB) was not read, so a lower cap might fall below it");
        if (min > cap) return ObjectFixOutcome.None(label, $"min server memory is {N(min)} MB, above the {N((long)cap)} MB cap: lower it first");
        var why = $"Max server memory is {N(current)} MB on a host with {N(physical)} MB of memory, so SQL Server can take memory the operating system needs. "
            + $"A cap of {N((long)cap)} MB leaves the operating system {N(physical - cap)} MB.";
        var cost = $"Lowering it shrinks the buffer pool and the plan cache to {N((long)cap)} MB: SQL Server releases the memory over the next seconds to minutes, "
            + "and pages it drops are read from disk again when next used. The cap leaves the operating system 1 GB, plus 1 GB for every 4 GB of memory from 4 GB to 16 GB, plus 1 GB for every 8 GB above 16 GB. "
            + "Other memory users on this host (other instances, services, applications) were not measured: a shared host needs a smaller cap.";
        return ConfigFix(s, option, sao, cap, why, MaxServerMemorySummary(s), cost, FixRisk.Medium, null);
    }

    private static string MaxServerMemorySummary(MaxServerMemorySubject s)
    {
        var (option, _) = ConfigOptionOf(FixClass.MaxServerMemory);
        return s.PhysicalMb is { } p && ServerSizing.MaxServerMemoryMb((int)Math.Min(int.MaxValue, p)) is { } cap
            ? $"Lower '{option}' to {N((long)cap)} MB so the operating system keeps the memory it needs."
            : $"Lower '{option}' so the operating system keeps the memory it needs.";
    }

    // optimize for ad hoc workloads

    private static ObjectFixOutcome OptimizeForAdHoc(OptimizeForAdHocSubject s)
    {
        var (option, sao) = ConfigOptionOf(FixClass.OptimizeForAdHoc);
        var label = "'" + option + "'";
        if (ConfigGap(s, option, sao) is { } gap) return ObjectFixOutcome.None(label, gap);
        if (s.Value == 1) return ObjectFixOutcome.None(label, "it is already 1");
        if (s.SingleUsePlans is not { } n)
            return ObjectFixOutcome.None(label, "single-use ad hoc plan-cache counts were not read; measure single-use plan share before enabling it");
        var evidence = $"{N(n)} single-use ad hoc plans hold {(s.SingleUseMb is { } mb ? N(mb) + " MB" : "an unread amount")} of the plan cache. ";
        var why = evidence + "With the option on, an ad hoc query's first run caches a small stub, and only its second run caches the full plan, so plans used once stop filling the plan cache.";
        var cost = "Plans already in the cache are not removed: they age out as before. An ad hoc query that runs a second time compiles again to cache its full plan.";
        return ConfigFix(s, option, sao, 1, why, OptimizeForAdHocSummary(s), cost, FixRisk.Low, null);
    }

    private static string OptimizeForAdHocSummary(OptimizeForAdHocSubject s) =>
        $"Turn on '{ConfigOptionOf(FixClass.OptimizeForAdHoc).Option}' so single-use ad hoc plans cache a small stub.";

    // backup checksum default

    private static ObjectFixOutcome BackupChecksumDefault(BackupChecksumDefaultSubject s, ServerTraits traits)
    {
        var (option, sao) = ConfigOptionOf(FixClass.BackupChecksumDefault);
        var label = "'" + option + "'";
        if (traits.MajorVersion is > 0 and < 12) return ObjectFixOutcome.None(label, "the option exists from SQL Server 2014 (major version 12) on");
        if (ConfigGap(s, option, sao) is { } gap) return ObjectFixOutcome.None(label, gap);
        if (s.Value == 1) return ObjectFixOutcome.None(label, "it is already 1");
        var why = "A backup that does not say CHECKSUM checks no page checksums, so it copies a damaged page into the backup without a word. "
            + "With the option on, every backup checks each page's checksum and writes a checksum of its own.";
        if (s.DatabasesWithoutChecksum is { } dbs && dbs > 0)
            why += $" {N(dbs)} databases do not use PAGE_VERIFY CHECKSUM, so most of their pages carry no checksum to check.";
        var cost = "A backup that used to succeed now FAILS when it reads a damaged page: that is the point, and the error names the page. "
            + "Checking checksums costs CPU during every backup that does not say NO_CHECKSUM. Pages written before PAGE_VERIFY CHECKSUM was set carry no checksum and are not checked.";
        return ConfigFix(s, option, sao, 1, why, BackupChecksumDefaultSummary(s), cost, FixRisk.Medium, null,
            Pre(FixPreconditionKind.DatabasesPageVerifyChecksum, "", NoDatabaseWithoutChecksum));
    }

    private static string BackupChecksumDefaultSummary(BackupChecksumDefaultSubject s) =>
        $"Turn on '{ConfigOptionOf(FixClass.BackupChecksumDefault).Option}' so every backup checks page checksums.";

    // backup compression default

    private static ObjectFixOutcome BackupCompressionDefault(BackupCompressionDefaultSubject s, ServerTraits traits)
    {
        var (option, sao) = ConfigOptionOf(FixClass.BackupCompressionDefault);
        var label = "'" + option + "'";
        if (traits.EngineEdition == 4) return ObjectFixOutcome.None(label, "this edition (Express, EngineEdition 4) cannot compress backups");
        if (ConfigGap(s, option, sao) is { } gap) return ObjectFixOutcome.None(label, gap);
        if (s.Value == 1) return ObjectFixOutcome.None(label, "it is already 1");
        var note = (traits.EngineEdition == 0 ? "The server's edition was not read. " : "")
            + "Express (EngineEdition 4) and Web cannot compress backups. EngineEdition does not tell Web from Standard, so on a server that may be Web, check the edition before running it.";
        var why = "Backups that do not say COMPRESSION are written uncompressed. With the option on, every backup is compressed unless it says NO_COMPRESSION, so it writes and stores less.";
        var cost = "Compression spends CPU during every backup that does not say NO_COMPRESSION: expect noticeably more CPU while a backup runs. "
            + "In return the backup file is usually much smaller, and the backup usually finishes sooner because it writes less.";
        return ConfigFix(s, option, sao, 1, why, BackupCompressionDefaultSummary(s), cost, FixRisk.Low, note);
    }

    private static string BackupCompressionDefaultSummary(BackupCompressionDefaultSubject s) =>
        $"Turn on '{ConfigOptionOf(FixClass.BackupCompressionDefault).Option}' so backups are compressed unless they say otherwise.";

    // ───────── file autogrowth ─────────

    private static ObjectFixOutcome FileAutogrowth(FileAutogrowthSubject s, ServerTraits traits)
    {
        var label = Label(s);
        if (Q(s.Database) is not { } db) return ObjectFixOutcome.None(label, "the database name cannot be quoted");
        if (string.IsNullOrWhiteSpace(s.Object) || Q(s.Object) is not { } file) return ObjectFixOutcome.None(label, "the file's logical name was not read");
        if (s.SizeMb is not { } size) return ObjectFixOutcome.None(label, "the file's size was not read");
        if (s.PercentGrowth is not { } percent) return ObjectFixOutcome.None(label, "whether the file grows by a percent was not read");
        var step = GrowthStepMb(size);
        if (!percent)
        {
            if (s.GrowthMb is not { } mb) return ObjectFixOutcome.None(label, "the file's fixed growth was not read");
            if (mb <= 0) return ObjectFixOutcome.None(label, "autogrowth is off for the file; this fix only changes how a file grows");
            if (mb >= step) return ObjectFixOutcome.None(label, $"it grows a fixed {FormatGrowth(mb)}, at or above the {step.ToString(Inv)} MB step for a file of {N(size)} MB");
        }
        var plain = s.Object.Replace("'", "''", StringComparison.Ordinal);
        var kind = s.IsLog ? "log" : "data";
        var now = percent
            ? (s.GrowthPct is { } pct ? $"by {N(pct)}% of its size" : "by a percentage of its size")
            : FormatGrowth(s.GrowthMb!.Value);
        var why = percent
            ? $"The {kind} file {file} of {db} ({N(size)} MB) grows {now} at a time, so every growth is larger than the last and takes longer."
            : $"The {kind} file {file} of {db} ({N(size)} MB) grows {now} at a time, so a busy file grows often in small steps.";
        if (s.IsLog) why += " Each log growth also adds virtual log files.";
        var cost = "Changing FILEGROWTH changes metadata only: it takes effect for the next growth and moves no data. "
            + ZeroFill($"Each later growth of {step.ToString(Inv)} MB", db, s.IsLog, s.Ifi, s.Encrypted)
            + (s.IsLog ? " On SQL Server 2022 and later a log growth of 64 MB or less adds 1 VLF, up to 1 GB adds 8, and larger adds 16." : "");
        string expected, rollback;
        if (percent)
        {
            expected = s.GrowthPct is { } p ? N(p) + "%" : AnyPercentGrowth;
            rollback = s.GrowthPct is { } p2
                ? $"-- The audit read a growth of {N(p2)}%.\nALTER DATABASE {db} MODIFY FILE (NAME = N'{plain}', FILEGROWTH = {N(p2)}%);"
                : $"-- Set FILEGROWTH of N'{plain}' in {db} back to its previous percentage (not read by the audit: check sys.master_files.growth before the change).";
        }
        else
        {
            var mb = s.GrowthMb!.Value;
            expected = FormatGrowth(mb);
            rollback = $"-- The audit read a fixed growth of {FormatGrowth(mb)}.\nALTER DATABASE {db} MODIFY FILE (NAME = N'{plain}', FILEGROWTH = {SqlSizeLiteral(mb)});";
        }
        var pres = new List<FixPrecondition>
        {
            DbOnline(s.Database),
            Pre(FixPreconditionKind.CapturedValueStillCurrent, s.Database, expected, name: s.Object),
        };
        return ObjectFixOutcome.Of(Fix(FixClass.FileAutogrowth, FixKind.Sql, db + " " + kind + " file " + file, why,
            $"ALTER DATABASE {db} MODIFY FILE (NAME = N'{plain}', FILEGROWTH = {SqlSizeLiteral(step)});",
            FileAutogrowthSummary(s), cost,
            new PlanFields(s.Database, FixRisk.Low, FixDisruption.Online, null, pres, rollback, FixRollbackKind.Statement,
                $"Confirm sys.master_files shows {file} of {db} growing a fixed {step.ToString(Inv)} MB (is_percent_growth = 0, growth = {(step * 128).ToString(Inv)} pages).")));
    }

    private static string FileAutogrowthSummary(FileAutogrowthSubject s)
    {
        var target = Label(s);
        return s.SizeMb is { } size
            ? $"Set {target} to grow a fixed {GrowthStepMb(size).ToString(Inv)} MB at a time."
            : $"Set {target} to grow a fixed number of MB at a time.";
    }

    // ───────── tempdb data files (lane change-plan-2b-tempdb-and-forced-parameterization, 2026-10-21) ─────────
    //
    // I-T1: this template never shrinks a file. It emits SIZE only for a file whose CURRENT size is below the target,
    // never a size at or below a file's current size, and never removes a file in the forward statement. Its rollback
    // removes each ADDED file (EMPTYFILE through tempdb.sys.sp_executesql first, then REMOVE FILE), sets each changed
    // growth back to the value the audit read, and says plainly that a size increase is not reversed.
    // Census: TempdbFilesNeverShrinkCensusTests.Every_composed_tempdb_fix_grows_never_shrinks_and_removes_what_it_adds
    // (a generated subject matrix, the composed statement applied to a model of the files).

    private const string TempdbName = "tempdb";

    /// <summary>R1: when startup sizes disagree, the target is the smallest multiple of this many MB strictly above the
    /// largest current size, so every data file gets a SIZE statement (a SIZE sets the size tempdb is recreated at).
    /// 64 MB keeps the increase small (OLD2017: 520 MB current, 8 MB startup, target 576 MB).</summary>
    internal const int TempdbSizeStepMb = 64;

    /// <summary>A tempdb size or growth as the plan and the CapturedValueStillCurrent probe both write it: whole MB
    /// ("520 MB"), else KB ("12808 KB"; a page is 8 KB, so the KB value is always whole). No thousands separator: the
    /// probe's T-SQL writes the same text (ChangePlanProbes, branch TempdbFiles).</summary>
    public static string TempdbValue(decimal mb) =>
        mb == decimal.Truncate(mb) ? mb.ToString("0", Inv) + " MB" : decimal.Round(mb * 1024m, 0).ToString("0", Inv) + " KB";

    /// <summary>INV-1: every T-SQL SIZE and fixed FILEGROWTH literal is an integer MB or KB, never a fraction (replaces GrowthSql and TempdbSql; census FixSqlSizeLiteralCensusTests).</summary>
    private static string SqlSizeLiteral(decimal mb) =>
        mb == decimal.Truncate(mb) ? mb.ToString("0", Inv) + "MB" : decimal.Round(mb * 1024m, 0).ToString("0", Inv) + "KB";

    /// <summary>A data file's captured state, "&lt;size&gt;, &lt;growth&gt;" (the probe writes the same text).</summary>
    internal static string TempdbFileState(TempdbDataFile f) =>
        TempdbValue(f.SizeMb ?? 0m) + ", " + (f.PercentGrowth ? N(f.GrowthPct ?? 0m) + "%" : TempdbValue(f.GrowthMb ?? 0m));

    /// <summary>The CapturedValueStillCurrent answer for tempdb's data-file count (the probe writes the same text).</summary>
    public static string TempdbFileCount(int n) => n.ToString(Inv) + " data files";

    /// <summary>The TempdbVolumeRoom answer: at least this many MB free (ChangePlanProbes.Judge parses the number).</summary>
    public static string TempdbRoomExpected(decimal mb) => "at least " + N((long)Math.Ceiling(mb)) + " MB free";

    /// <summary>R1: the target size. The largest current size, or, when any startup size differs from its current size or
    /// from the others, the smallest multiple of <see cref="TempdbSizeStepMb"/> strictly above it.</summary>
    internal static decimal TempdbTargetSizeMb(decimal largestCurrentMb, bool startupMismatch) =>
        startupMismatch ? (decimal.Floor(largestCurrentMb / TempdbSizeStepMb) + 1) * TempdbSizeStepMb : largestCurrentMb;

    /// <summary>R8: the target growth. When every data file grows by the same fixed MB above 0, keep it; otherwise the
    /// fixed growth above 0 held by more data files than any other; otherwise <see cref="GrowthStepMb"/> of the target size.</summary>
    internal static decimal TempdbTargetGrowthMb(IReadOnlyList<TempdbDataFile> files, decimal targetSizeMb)
    {
        var fixedGrowths = files.Where(f => !f.PercentGrowth && f.GrowthMb > 0).Select(f => f.GrowthMb!.Value).ToList();
        if (fixedGrowths.Count == files.Count && fixedGrowths.Distinct().Count() == 1) return fixedGrowths[0];
        var groups = fixedGrowths.GroupBy(g => g).Select(g => (Mb: g.Key, Files: g.Count())).OrderByDescending(g => g.Files).ToList();
        if (groups.Count == 1 || (groups.Count > 1 && groups[0].Files > groups[1].Files)) return groups[0].Mb;
        return GrowthStepMb(targetSizeMb);
    }

    /// <summary>The folder of a physical file name: everything before the last path separator, or null when it has none.</summary>
    private static (string Folder, char Separator)? FolderOf(string path)
    {
        var i = path.LastIndexOfAny(new[] { '\\', '/' });
        return i > 0 ? (path.Substring(0, i), path[i]) : ((string, char)?)null;
    }

    private static ObjectFixOutcome TempdbFiles(TempdbFilesSubject s)
    {
        var label = Label(s);
        if (!string.Equals(s.Database, TempdbName, StringComparison.OrdinalIgnoreCase))
            return ObjectFixOutcome.None(label, $"the row names database {s.Database}, not tempdb");
        if (ServerSizing.TempdbDataFileCount(s.CpuCount) is not { } targetCount)
            return ObjectFixOutcome.None(label, "the number of logical processors (cpu_count) was not read");
        if (s.Files.Count == 0) return ObjectFixOutcome.None(label, "no tempdb data file was read");
        foreach (var f in s.Files)
        {
            if (f.SizeMb is null || f.StartupMb is null)
                return ObjectFixOutcome.None(label, $"tempdb.sys.database_files and sys.master_files disagree about data file {f.Name} (file_id {f.FileId.ToString(Inv)}): only {(f.SizeMb is null ? "sys.master_files" : "tempdb.sys.database_files")} lists it");
            if (!IndexDdl.IsQuotable(f.Name)) return ObjectFixOutcome.None(label, "a data file's logical name cannot be quoted");
            if (FolderOf(f.Path) is null) return ObjectFixOutcome.None(label, $"the folder of data file {f.Name} could not be read from its path");
            if (f.PercentGrowth ? f.GrowthPct is null : f.GrowthMb is null)
                return ObjectFixOutcome.None(label, $"the growth of data file {f.Name} was not read");
        }

        var files = s.Files.OrderBy(f => f.FileId).ToList();
        var cpu = s.CpuCount!.Value;
        var largest = files.Max(f => f.SizeMb!.Value);
        var startupMismatch = files.Any(f => f.StartupMb != f.SizeMb) || files.Select(f => f.StartupMb).Distinct().Count() > 1;
        var targetSize = TempdbTargetSizeMb(largest, startupMismatch);
        var targetGrowth = TempdbTargetGrowthMb(files, targetSize);
        var grow = files.Where(f => f.SizeMb < targetSize).ToList();
        var regrow = files.Where(f => f.PercentGrowth || f.GrowthMb != targetGrowth).ToList();
        var missing = Math.Max(0, targetCount - files.Count);
        if (missing == 0 && grow.Count == 0 && regrow.Count == 0 && !startupMismatch)
            return ObjectFixOutcome.None(label, $"tempdb already has {files.Count.ToString(Inv)} data files for {N(cpu)} logical processors, all at {TempdbValue(largest)} "
                + $"with the same startup size and the same fixed growth of {TempdbValue(targetGrowth)}");

        // New files: temp<n> for the lowest n >= 2 that is neither a logical name nor a physical file name in the subject (R12).
        var (folder, sep) = FolderOf(files[0].Path)!.Value;
        var names = new HashSet<string>(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var physical = new HashSet<string>(files.Select(f => f.Path.Substring(f.Path.LastIndexOfAny(new[] { '\\', '/' }) + 1)), StringComparer.OrdinalIgnoreCase);
        var added = new List<(string Name, string Path)>();
        for (var n = 2; added.Count < missing; n++)
        {
            var name = "temp" + n.ToString(Inv);
            if (!names.Contains(name) && !physical.Contains(name + ".ndf")) added.Add((name, folder + sep + name + ".ndf"));
        }

        static string Lit(string v) => v.Replace("'", "''", StringComparison.Ordinal);
        var lines = new List<string>();
        foreach (var f in grow) lines.Add($"ALTER DATABASE tempdb MODIFY FILE (NAME = N'{Lit(f.Name)}', SIZE = {SqlSizeLiteral(targetSize)});");
        foreach (var f in regrow) lines.Add($"ALTER DATABASE tempdb MODIFY FILE (NAME = N'{Lit(f.Name)}', FILEGROWTH = {SqlSizeLiteral(targetGrowth)});");
        foreach (var (name, path) in added)
            lines.Add($"ALTER DATABASE tempdb ADD FILE (NAME = N'{Lit(name)}', FILENAME = N'{Lit(path)}', SIZE = {SqlSizeLiteral(targetSize)}, FILEGROWTH = {SqlSizeLiteral(targetGrowth)});");

        var finalCount = files.Count + added.Count;
        var why = "Equal tempdb data files, one per logical processor up to 8, spread allocations evenly and cut PAGELATCH waits on tempdb's allocation pages.";
        if (missing > 0) why += $" tempdb has {files.Count.ToString(Inv)} data files on a server with {N(cpu)} logical processors, so it needs {targetCount.ToString(Inv)}.";
        if (files.Select(f => f.SizeMb).Distinct().Count() > 1) why += " Its data files are not all the same size, so proportional fill does not spread new allocations evenly across them.";
        if (startupMismatch) why += " Not every file's startup size matches its current size, so a restart brings tempdb back at different sizes.";
        if (regrow.Count > 0) why += " Its data files do not all grow by the same fixed amount, so one growth leaves them unequal.";

        var cost = new List<string>();
        if (added.Count > 0) cost.Add("The new files are used at once: proportional fill sends new allocations to the emptiest files first until the files even out.");
        var addMb = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var firstIn = new Dictionary<string, TempdbDataFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) firstIn.TryAdd(FolderOf(f.Path)!.Value.Folder, f);
        foreach (var f in grow) addMb[FolderOf(f.Path)!.Value.Folder] = addMb.GetValueOrDefault(FolderOf(f.Path)!.Value.Folder) + (targetSize - f.SizeMb!.Value);
        if (added.Count > 0) addMb[folder] = addMb.GetValueOrDefault(folder) + added.Count * targetSize;
        if (grow.Count > 0 || added.Count > 0)
        {
            var what = added.Count > 0 && grow.Count > 0 ? "Adding the new files and growing the existing ones" : added.Count > 0 ? "Adding the new files" : "Growing the files";
            cost.Add(ZeroFill(what, TempdbName, isLog: false, s.Ifi, s.Encrypted));
            cost.Add(addMb.Count == 1
                ? $"The change takes {N((long)Math.Ceiling(addMb.Values.Single()))} MB more disk space in {addMb.Keys.Single()}."
                : $"The change takes {N((long)Math.Ceiling(addMb.Values.Sum()))} MB more disk space across {addMb.Count.ToString(Inv)} folders.");
        }
        if (regrow.Count > 0) cost.Add("Changing FILEGROWTH changes metadata only: it takes effect for the next growth and moves no data.");
        if (startupMismatch)
        {
            var differ = files.Where(f => f.StartupMb != f.SizeMb).ToList();
            var today = differ.Count == 0
                ? "the files' startup sizes are not all the same"
                : differ.Select(f => (f.SizeMb, f.StartupMb)).Distinct().Count() == 1 && differ.Count == files.Count
                    ? $"every data file is {TempdbValue(files[0].SizeMb!.Value)} now but starts at {TempdbValue(files[0].StartupMb!.Value)}"
                    : string.Join(", ", differ.Select(f => $"{f.Name} is {TempdbValue(f.SizeMb!.Value)} now but starts at {TempdbValue(f.StartupMb!.Value)}"));
            cost.Add($"At the next restart SQL Server recreates tempdb at each file's startup size, and today {today}. "
                + $"Each SIZE statement sets the startup size too, so after the change tempdb comes back at {TempdbValue(targetSize)} per file.");
        }
        else if (grow.Count > 0 || added.Count > 0)
            cost.Add("SQL Server recreates tempdb at these sizes at every restart, so the new sizes and files stay.");
        if (added.Count > 0)
            cost.Add($"ADD FILE fails if a file named {string.Join(" or ", added.Select(a => a.Name + ".ndf"))} already exists in {folder}: SQLTriage cannot see the disk.");

        // Rollback (I-T1, R4): remove each added file (EMPTYFILE first, run inside tempdb with no USE), restore each changed
        // growth to the value the audit read, and name each size increase as not reversed.
        var rb = new List<string>();
        if (added.Count > 0) rb.Add("-- SQL Server can refuse to empty the file while sessions use pages in it (we saw this twice on a test server). Then the file stays and nothing else is lost: run these lines again when tempdb is quiet, or after the next restart, when the file starts empty.");
        foreach (var (name, _) in added)
        {
            rb.Add($"EXEC tempdb.sys.sp_executesql N'DBCC SHRINKFILE (N''{name.Replace("'", "''''", StringComparison.Ordinal)}'', EMPTYFILE);';");
            rb.Add($"ALTER DATABASE tempdb REMOVE FILE {Q(name)};");
        }
        foreach (var f in regrow)
            rb.Add(f.PercentGrowth
                ? $"-- The audit read a growth of {N(f.GrowthPct!.Value)}% for N'{Lit(f.Name)}'.\nALTER DATABASE tempdb MODIFY FILE (NAME = N'{Lit(f.Name)}', FILEGROWTH = {N(f.GrowthPct!.Value)}%);"
                : $"-- The audit read a fixed growth of {TempdbValue(f.GrowthMb!.Value)} for N'{Lit(f.Name)}'.\nALTER DATABASE tempdb MODIFY FILE (NAME = N'{Lit(f.Name)}', FILEGROWTH = {SqlSizeLiteral(f.GrowthMb!.Value)});");
        foreach (var f in grow)
            rb.Add($"-- Not reversed: data file N'{Lit(f.Name)}' was {TempdbValue(f.SizeMb!.Value)} (startup {TempdbValue(f.StartupMb!.Value)}) and keeps the new size of {TempdbValue(targetSize)}.");

        // R5: one captured value for the count, one per data file the fix changes. R11: one volume check per folder written to.
        var pres = new List<FixPrecondition> { Pre(FixPreconditionKind.CapturedValueStillCurrent, TempdbName, TempdbFileCount(files.Count)) };
        foreach (var f in files.Where(f => grow.Contains(f) || regrow.Contains(f)))
            pres.Add(Pre(FixPreconditionKind.CapturedValueStillCurrent, TempdbName, TempdbFileState(f), name: f.Name));
        foreach (var (dir, mb) in addMb.Where(kv => kv.Value > 0).OrderBy(kv => firstIn[kv.Key].FileId))
            pres.Add(Pre(FixPreconditionKind.TempdbVolumeRoom, TempdbName, TempdbRoomExpected(mb), name: firstIn[dir].Name));

        // R7: Online for a growth-only fix, or when IFI is on and tempdb is not encrypted; otherwise the zero-fill needs a quiet period.
        var growthOnly = grow.Count == 0 && added.Count == 0;
        var disruption = growthOnly || (s.Ifi == true && s.Encrypted == false) ? FixDisruption.Online : FixDisruption.QuietPeriod;
        var verify = $"Confirm tempdb.sys.database_files shows {finalCount.ToString(Inv)} data files (type 0), each at {TempdbValue(targetSize)} and growing a fixed "
            + $"{TempdbValue(targetGrowth)} (is_percent_growth = 0), and sys.master_files (database_id 2) shows the same size for each: the size tempdb comes back at after a restart.";
        return ObjectFixOutcome.Of(Fix(FixClass.TempdbFiles, FixKind.Sql, "tempdb data files", why, string.Join("\n", lines), TempdbFilesSummary(s),
            string.Join(" ", cost),
            new PlanFields(TempdbName, FixRisk.Medium, disruption, null, pres, string.Join("\n", rb),
                added.Count > 0 || regrow.Count > 0 ? FixRollbackKind.Statement : FixRollbackKind.NotReversible, verify)));
    }

    private static string TempdbFilesSummary(TempdbFilesSubject s) =>
        ServerSizing.TempdbDataFileCount(s.CpuCount) is { } n
            ? $"Give tempdb at least {n.ToString(Inv)} data files of the same size that grow by the same fixed amount."
            : "Give tempdb one data file per logical processor, up to 8, of the same size and the same fixed growth.";

    // ───────── forced parameterization (lane change-plan-2b-tempdb-and-forced-parameterization, 2026-10-21) ─────────
    //
    // I-C4 (the safety invariant of this class): the token PARAMETERIZATION FORCED is only ever emitted in a fix whose Risk
    // is High and whose Preconditions include the QueryStoreBaseline pre-check, and never for a subject with no baseline.
    // Summarize and every None sentence are worded without it. Census:
    // ForcedParameterizationSafetyCensusTests.The_forced_token_appears_only_in_a_high_risk_fix_with_the_baseline_pre_check
    // (every class over Branches plus a generated subject matrix; every emitted string, Summarize on its own included).

    /// <summary>N: the days of Query Store history the baseline needs. A week covers the weekly business cycle, so the
    /// baseline holds every regular workload at least once.</summary>
    public const int BaselineDays = 7;

    /// <summary>How many of the last <see cref="BaselineDays"/> UTC dates must hold a Query Store interval (R10: today may
    /// be partial, so 6 of 7).</summary>
    public const int BaselineCoveredDays = 6;

    /// <summary>The expected answer of the QueryStoreBaseline probe (ChangePlanProbes.Judge applies <see cref="HasQueryStoreBaseline"/>).</summary>
    public static readonly string QueryStoreBaselineExpected =
        $"READ_WRITE, at least {BaselineDays.ToString(Inv)} days, at least {BaselineCoveredDays.ToString(Inv)} of the last {BaselineDays.ToString(Inv)} days covered";

    /// <summary>THE baseline rule (R10), for the composer and ChangePlanProbes.Judge alike: Query Store READ_WRITE, at least
    /// <see cref="BaselineDays"/> days of history, and intervals on at least <see cref="BaselineCoveredDays"/> of the last
    /// <see cref="BaselineDays"/> UTC dates.</summary>
    public static bool HasQueryStoreBaseline(string? state, decimal? historyDays, int? coveredDays) =>
        string.Equals(state, "READ_WRITE", StringComparison.OrdinalIgnoreCase)
        && historyDays is { } days && days >= BaselineDays
        && coveredDays is { } covered && covered >= BaselineCoveredDays;

    private static string Days(decimal d) => d == 1m ? "1 day" : N(d) + " days";

    /// <summary>Why there is no baseline, naming what the server showed (the None sentence).</summary>
    private static string BaselineGap(ForcedParameterizationSubject s, string db)
    {
        var first = $"forced parameterization comes after a Query Store baseline of {BaselineDays.ToString(Inv)} days";
        if (string.IsNullOrWhiteSpace(s.QueryStoreState)) return first + $", and the Query Store state of {db} was not read";
        if (!string.Equals(s.QueryStoreState, "READ_WRITE", StringComparison.OrdinalIgnoreCase)) return first + $", and Query Store on {db} is {s.QueryStoreState}";
        if (s.QsHistoryDays is not { } days) return first + $", and the Query Store history of {db} was not read";
        if (days < BaselineDays) return first + $", and Query Store on {db} holds {Days(days)} of history";
        if (s.QsCoveredDays is not { } covered) return first + $", and which of the last {BaselineDays.ToString(Inv)} days Query Store on {db} covers was not read";
        return first + $", and Query Store on {db} holds intervals on only {covered.ToString(Inv)} of the last {BaselineDays.ToString(Inv)} days";
    }

    private static ObjectFixOutcome ForcedParameterization(ForcedParameterizationSubject s)
    {
        var label = Label(s);
        if (Q(s.Database) is not { } db) return ObjectFixOutcome.None(label, "the database name cannot be quoted");
        if (s.IsForced is null) return ObjectFixOutcome.None(label, "is_parameterization_forced was not read");
        if (s.IsForced == true) return ObjectFixOutcome.None(label, "it already uses forced parameterization");
        if (!HasQueryStoreBaseline(s.QueryStoreState, s.QsHistoryDays, s.QsCoveredDays)) return ObjectFixOutcome.None(label, BaselineGap(s, db));

        var evidence = s.SingleUsePlans is { } n
            ? $" {N(n)} single-use plans of {db} hold {(s.SingleUseMb is { } mb ? N(mb) + " MB" : "an unread amount")} of the plan cache."
            : "";
        var why = $"Forced parameterization lets queries that differ only in their literal values share one cached plan, so {db} compiles less and fills less of the plan cache."
            + evidence
            + $" Query Store on {db} is READ_WRITE with {Days(s.QsHistoryDays!.Value)} of history and intervals on {s.QsCoveredDays!.Value.ToString(Inv)} of the last {BaselineDays.ToString(Inv)} days, so there is a baseline to compare the change with.";
        var cost = $"Changing the setting removes the plans of {db} from the plan cache, so every query in it compiles again on its next run. "
            + "Queries whose best plan depends on the literal value can get a worse shared plan: compare Query Store's regressed queries with the baseline after the change. "
            + "One query form can be kept on simple parameterization with a TEMPLATE plan guide (sp_get_query_template, then sp_create_plan_guide with @type = N'TEMPLATE' "
            + "and @hints = N'OPTION(PARAMETERIZATION SIMPLE)'). The PARAMETERIZATION hint works only inside a plan guide, never written into the query itself. "
            + "After this change the next audit shows check ST-0289 as WARN, because that check warns when any user database uses forced parameterization: the Query Store baseline is the measured reason it asks for.";
        var pres = new List<FixPrecondition>
        {
            DbOnline(s.Database),
            Pre(FixPreconditionKind.CapturedValueStillCurrent, s.Database, ParameterizationSimple),
            Pre(FixPreconditionKind.QueryStoreBaseline, s.Database, QueryStoreBaselineExpected),
        };
        return ObjectFixOutcome.Of(Fix(FixClass.ForcedParameterization, FixKind.Sql, db + " parameterization", why,
            $"ALTER DATABASE {db} SET PARAMETERIZATION FORCED;", ForcedParameterizationSummary(s), cost,
            new PlanFields(s.Database, FixRisk.High, FixDisruption.QuietPeriod, null, pres,
                $"-- The audit read PARAMETERIZATION SIMPLE (is_parameterization_forced = 0) on {db}.\nALTER DATABASE {db} SET PARAMETERIZATION SIMPLE;",
                FixRollbackKind.Statement,
                $"Confirm sys.databases shows is_parameterization_forced = 1 for {db}. The plan-cache readings straight after the change reflect the flush the change causes: "
                + "compare them, and Query Store's regressed queries, with the baseline after the workload has run a full cycle.")));
    }

    /// <summary>The CapturedValueStillCurrent answer of a database on simple parameterization (the probe reads SIMPLE or FORCED).</summary>
    public const string ParameterizationSimple = "SIMPLE";

    private static string ForcedParameterizationSummary(ForcedParameterizationSubject s) =>
        $"Turn on forced parameterization for {Q(s.Database) ?? s.Database} once Query Store holds a {BaselineDays.ToString(Inv)}-day baseline.";
}

