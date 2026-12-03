/* In the name of God, the Merciful, the Compassionate */

// ── THE ONE INDEX DDL BUILDER (lane index-ddl-guardrails, 2026-10-07) ─────────────────────────
//
// INVARIANT I-0. Every index DDL statement the product OFFERS a user (a copy button, a script box, a
// downloaded .sql, report text, the plan-viewer pane) or EXECUTES is built here. No other product code
// composes index DDL text. Each sub-invariant is held by this class itself, so every caller gets it:
//
//   I-1 parses on SQL Server 2014+: plain CREATE / DROP / ALTER INDEX / UPDATE STATISTICS text, no
//       STRING_AGG, no FOR XML, and NO `USE` (SET PARSEONLY still executes USE, Msg 911).
//   I-2 names its database: the ON target is always [db].[schema].[table]; an unknown part is a refusal.
//   I-3 quotes every identifier with QUOTENAME semantics; a generated index name is ASCII, <= 128
//       characters, deterministic and distinct per key/include set.
//   I-4 never offers DROP for a primary key, a unique index, a unique constraint or a clustered index.
//       There is no DISABLE builder at all.
//   I-5 every script carries the guardrail text from ONE definition (IndexDdlGuardrails below).
//
// Behaviour is pinned by IndexDdlTests (offline, exact text), IndexDdlParseLiveTests (PARSEONLY on
// the armed instances) and IndexDdlListMembershipLiveTests (executed on AG2). THE SET, "no other product
// code composes index DDL text", is IndexDdlEmissionCensusTests: a structural walk of the product IL with
// a character classifier, so a tripwire on the literal side, not the guarantee. The public builders are named Format* on purpose: RbacPageGateCensusTests and
// RbacComponentGateCensusTests read an acting verb (Create, Drop, ...) anywhere in a called method's
// name unless the name starts with a reader prefix, and Format is one.

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace SQLTriage.Data.Services;

/// <summary>Which index operation a script performs. One guardrail definition per value.</summary>
public enum IndexDdlOperation
{
    Create,
    Drop,
    Rebuild,
    Reorganize,
    UpdateStatistics,
}

/// <summary>
/// The object an index statement targets. All three parts are required (I-2): a statement that names
/// no database runs in whichever database the session landed in. Raw names, never bracketed.
/// </summary>
public sealed record IndexTarget(string? Database, string? Schema, string? Table);

/// <summary>
/// Catalog facts about an EXISTING index, read by the caller, that decide whether DROP may be offered
/// (I-4). <see cref="IsClustered"/> covers rowstore and columnstore (index_id = 1).
/// </summary>
public sealed record IndexFacts(bool IsPrimaryKey, bool IsUnique, bool IsUniqueConstraint, bool IsClustered)
{
    /// <summary>Reads since <see cref="UsageSince"/>, when the caller measured them.</summary>
    public long? Reads { get; init; }

    /// <summary>Writes since <see cref="UsageSince"/>, when the caller measured them.</summary>
    public long? Writes { get; init; }

    /// <summary>When the usage counters started (sqlserver_start_time, server clock). Null = not read.</summary>
    public DateTime? UsageSince { get; init; }

    /// <summary>
    /// The facts of an index THIS product just created through the gated remediation: nonclustered,
    /// non-unique, not a key. Used for the remediation's own rollback DROP, never for a server read.
    /// </summary>
    public static IndexFacts CreatedByThisRemediation => new(false, false, false, false);
}

/// <summary>
/// A built index statement, in the three renderings I-5 asks for.
/// </summary>
/// <param name="Operation">What the statement does.</param>
/// <param name="Statement">ONE executable statement: three-part target, no comment, no USE, one trailing ';'.</param>
/// <param name="Target">The quoted three-part target, <c>[db].[schema].[table]</c>.</param>
/// <param name="Header">The guardrail text as T-SQL comment lines, for copy and download.</param>
/// <param name="AdviceText">The same guardrail text as plain prose, for UI advice and confirm dialogs.</param>
/// <param name="Rollback">The rollback: a statement where one exists, otherwise a sentence.</param>
public sealed record IndexScript(
    IndexDdlOperation Operation,
    string Statement,
    string Target,
    string Header,
    string AdviceText,
    string Rollback)
{
    private const string NewLine = "\n";

    /// <summary>What a copy button or a downloaded .sql carries: the guardrail header, then the statement.</summary>
    public string Script => string.Concat(Header, NewLine, Statement);
}

/// <summary>A builder's answer: a script, or the sentence that says why none is offered.</summary>
public sealed record IndexScriptResult(bool Ok, IndexScript? Script, string? RefusalText)
{
    internal static IndexScriptResult Success(IndexScript script) => new(true, script, null);
    internal static IndexScriptResult Refused(string why) => new(false, null, why);
}

/// <summary>
/// The plan viewer's suggested-index SPEC. The JS layer reads it off the plan and sends raw names;
/// it never builds DDL text (I-0). Property names bind case-insensitively from the JS object
/// <c>{ database, schema, table, keyColumns, includeColumns }</c>.
/// </summary>
public sealed class SuggestedIndexSpec
{
    public string? Database { get; set; }
    public string? Schema { get; set; }
    public string? Table { get; set; }
    public List<string>? KeyColumns { get; set; }
    public List<string>? IncludeColumns { get; set; }
}

/// <summary>What the plan viewer's preview callback returns: advice, the comment header and the {OPTION} template.</summary>
public sealed record SuggestedIndexPreview(string Advice, string Header, string Template);

/// <summary>
/// THE index DDL builder. See the invariant block at the top of this file.
/// </summary>
public static class IndexDdl
{
    /// <summary>SQL Server's identifier limit, and QUOTENAME's input limit.</summary>
    public const int MaxIdentifierLength = 128;

    /// <summary>
    /// QUOTENAME semantics: <c>[</c> + the name with every <c>]</c> doubled + <c>]</c>. Refuses (throws)
    /// a null or empty name, a name over 128 characters (QUOTENAME returns NULL there) and a name
    /// holding a control character (a line break inside a name would let a line-based comment
    /// stripper, such as IndexOptionSubstitution.Apply, change the statement).
    ///
    /// <para>Self-contained on purpose: service-first change U8c will later absorb this quoting helper
    /// as the house identifier quoter. Pinned by IndexDdlTests.</para>
    ///
    /// <para>The DDL-hole guard trusts this method's output: a CREATE/ALTER TABLE or INSERT INTO hole proved to come
    /// from here is accepted without an allowlist entry, so weakening these semantics weakens that guard
    /// (LiveQueriesPanelProvisioningRemovedTests.NoProductSourceBuildsDdlFromAnIdentifierHoleOutsideTheAllowlist,
    /// proof pinned by DdlHoleProvenanceTests).</para>
    /// </summary>
    public static string QuoteName(string name)
    {
        if (!IsQuotable(name, out var why)) throw new ArgumentException(why, nameof(name));
        return "[" + name.Replace("]", "]]") + "]";
    }

    /// <summary>True when <see cref="QuoteName"/> would accept the name.</summary>
    public static bool IsQuotable(string? name) => IsQuotable(name, out _);

    private static bool IsQuotable(string? name, out string why)
    {
        why = "";
        if (string.IsNullOrEmpty(name)) { why = "an empty name cannot be quoted as a SQL Server identifier"; return false; }
        if (name.Length > MaxIdentifierLength)
        {
            why = $"a name of {name.Length} characters is longer than SQL Server's {MaxIdentifierLength}-character identifier limit";
            return false;
        }
        foreach (var ch in name)
            if (char.IsControl(ch)) { why = "a name holding a control character (such as a line break) is not offered in a script"; return false; }
        return true;
    }

    /// <summary>
    /// The inverse of <see cref="QuoteName"/> for text read from a plan or a DMV: strips exactly ONE
    /// outer <c>[</c>/<c>]</c> pair and un-doubles <c>]]</c>. Text that is not bracketed comes back
    /// unchanged. (String.Trim('[', ']') strips EVERY edge bracket, so a name ending in <c>]</c> lost
    /// characters and a doubled <c>]]</c> stayed doubled.)
    /// </summary>
    public static string UnquoteIdentifier(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length >= 2 && text[0] == '[' && text[^1] == ']')
            return text.Substring(1, text.Length - 2).Replace("]]", "]");
        return text;
    }

    /// <summary>
    /// A generated index name: <c>IX_</c> + the ASCII-sanitised table + up to three key columns + <c>_</c>
    /// + six hex digits of SHA-256 over the database, schema, table, keys and includes. ASCII
    /// <c>[A-Za-z0-9_]</c> only, at most 128 characters, the same input always gives the same name, and
    /// two different key or include sets differ in the suffix. The column list never reaches the name
    /// unsanitised, so the R3-07 shape (<c>IX_MTab_A, B</c>) cannot occur.
    /// </summary>
    public static string FormatIndexName(
        string? database, string? schema, string? table,
        IReadOnlyList<string>? keyColumns, IReadOnlyList<string>? includeColumns = null)
    {
        var keys = keyColumns ?? Array.Empty<string>();
        var includes = includeColumns ?? Array.Empty<string>();

        var sb = new StringBuilder("IX_");
        sb.Append(Sanitise(table));
        foreach (var k in keys.Take(3)) sb.Append('_').Append(Sanitise(k));

        // Unit separators and counts, so ("a","bc") and ("ab","c") hash differently.
        var material = new StringBuilder();
        foreach (var part in new[] { database, schema, table }) material.Append(part ?? "").Append('\u001F');
        material.Append('K').Append(keys.Count).Append('\u001F');
        foreach (var k in keys) material.Append(k).Append('\u001F');
        material.Append('I').Append(includes.Count).Append('\u001F');
        foreach (var c in includes) material.Append(c).Append('\u001F');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material.ToString()));
        var suffix = "_" + Convert.ToHexString(hash, 0, 3);

        var name = sb.ToString();
        if (name.Length + suffix.Length > MaxIdentifierLength) name = name.Substring(0, MaxIdentifierLength - suffix.Length);
        return name + suffix;
    }

    private static string Sanitise(string? s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s ?? "")
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_')
                sb.Append(ch);
        return sb.Length == 0 ? "x" : sb.ToString();
    }

    /// <summary>
    /// CREATE NONCLUSTERED INDEX. When <paramref name="indexName"/> is null the name comes from
    /// <see cref="FormatIndexName"/>. With <paramref name="withOptionsTemplate"/> the statement ends in
    /// the plan viewer's <c>WITH (ONLINE = {ONLINE}, ...)</c> template, which
    /// <see cref="SQLTriage.Data.IndexOptionSubstitution.Apply"/> fills; names holding a brace are then
    /// refused, because that substitution would rewrite them. <paramref name="online"/> (ignored with the template)
    /// ends the statement in <c>WITH (ONLINE = ON)</c>; the caller decides from the server's EngineEdition
    /// (ObjectFixComposer, lane sqltriage-fix-text-for-named-objects).
    /// </summary>
    public static IndexScriptResult FormatCreateIndex(
        IndexTarget? target,
        IReadOnlyList<string>? keyColumns,
        IReadOnlyList<string>? includeColumns = null,
        string? indexName = null,
        bool withOptionsTemplate = false,
        bool online = false)
    {
        if (!TryTarget(target, out var qt, out var why)) return IndexScriptResult.Refused(why);
        var keys = keyColumns ?? Array.Empty<string>();
        var includes = includeColumns ?? Array.Empty<string>();
        if (keys.Count == 0)
            return IndexScriptResult.Refused("The column list could not be read for this suggestion, so no CREATE INDEX script is offered.");

        var quotedKeys = new List<string>();
        foreach (var k in keys)
        {
            if (!TryQuote(k, "key column", withOptionsTemplate, out var q, out why)) return IndexScriptResult.Refused(why);
            quotedKeys.Add(q);
        }
        var quotedIncludes = new List<string>();
        foreach (var c in includes)
        {
            if (!TryQuote(c, "included column", withOptionsTemplate, out var q, out why)) return IndexScriptResult.Refused(why);
            quotedIncludes.Add(q);
        }

        var name = indexName ?? FormatIndexName(target!.Database, target.Schema, target.Table, keys, includes);
        if (!TryQuote(name, "index", withOptionsTemplate, out var qn, out why)) return IndexScriptResult.Refused(why);

        var sb = new StringBuilder("CREATE NONCLUSTERED INDEX ");
        sb.Append(qn).Append(" ON ").Append(qt).Append(" (").Append(string.Join(", ", quotedKeys)).Append(')');
        if (quotedIncludes.Count > 0) sb.Append(" INCLUDE (").Append(string.Join(", ", quotedIncludes)).Append(')');
        if (withOptionsTemplate)
            sb.Append(" WITH (ONLINE = {ONLINE}, SORT_IN_TEMPDB = {SORT_IN_TEMPDB}, MAXDOP = {MAXDOP}, DATA_COMPRESSION = {COMPRESSION}{RESUMABLE}{SEQUENTIAL_KEY})");
        else if (online)
            sb.Append(" WITH (ONLINE = ON)");
        sb.Append(';');

        var rollback = "DROP INDEX " + qn + " ON " + qt + ";";
        return Built(IndexDdlOperation.Create, sb.ToString(), qt, rollback, null);
    }

    /// <summary>
    /// DROP INDEX for an EXISTING index, given the catalog facts the caller read. Refuses a primary
    /// key, a unique constraint, a unique index and a clustered index (I-4), each with a sentence.
    /// </summary>
    public static IndexScriptResult FormatDropIndex(IndexTarget? target, string? indexName, IndexFacts? facts)
    {
        if (!TryTarget(target, out var qt, out var why)) return IndexScriptResult.Refused(why);
        if (!TryQuote(indexName, "index", false, out _, out why)) return IndexScriptResult.Refused(why);
        if (facts is null)
            return IndexScriptResult.Refused("The index's catalog facts were not read, so SQLTriage cannot tell whether it is a key, unique or clustered, and offers no DROP.");
        if (facts.IsPrimaryKey)
            return IndexScriptResult.Refused("This index is a primary key. SQLTriage does not offer DROP for a primary key.");
        if (facts.IsUniqueConstraint)
            return IndexScriptResult.Refused("This index backs a unique constraint. SQLTriage does not offer DROP for a unique constraint.");
        if (facts.IsUnique)
            return IndexScriptResult.Refused("This index is unique, so it may enforce a rule the data relies on. SQLTriage does not offer DROP for a unique index.");
        if (facts.IsClustered)
            return IndexScriptResult.Refused("This index is clustered: it is the table's data. SQLTriage does not offer DROP for a clustered index.");

        var statement = $"DROP INDEX {QuoteName(indexName)} ON {qt};";
        var rollback = IndexDdlGuardrails.FormatRollback(IndexDdlOperation.Drop);
        return Built(IndexDdlOperation.Drop, statement, qt, rollback, facts);
    }

    /// <summary>ALTER INDEX ... REBUILD, optionally WITH (ONLINE = ON) and/or SORT_IN_TEMPDB = ON.</summary>
    public static IndexScriptResult FormatRebuild(IndexTarget? target, string? index, bool online = false, bool sortInTempDb = false)
    {
        if (!TryTarget(target, out var qt, out var why)) return IndexScriptResult.Refused(why);
        if (!TryQuote(index, "index", false, out var qi, out why)) return IndexScriptResult.Refused(why);

        var options = new List<string>();
        if (online) options.Add("ONLINE = ON");
        if (sortInTempDb) options.Add("SORT_IN_TEMPDB = ON");
        var with = options.Count > 0 ? " WITH (" + string.Join(", ", options) + ")" : "";

        var statement = "ALTER INDEX " + qi + " ON " + qt + " REBUILD" + with + ";";
        var rollback = IndexDdlGuardrails.FormatRollback(IndexDdlOperation.Rebuild);
        return Built(IndexDdlOperation.Rebuild, statement, qt, rollback, null);
    }

    /// <summary>ALTER INDEX ... REORGANIZE.</summary>
    public static IndexScriptResult FormatReorganize(IndexTarget? target, string? index)
    {
        if (!TryTarget(target, out var qt, out var why)) return IndexScriptResult.Refused(why);
        if (!TryQuote(index, "index", false, out var qi, out why)) return IndexScriptResult.Refused(why);

        var statement = "ALTER INDEX " + qi + " ON " + qt + " REORGANIZE;";
        var rollback = IndexDdlGuardrails.FormatRollback(IndexDdlOperation.Reorganize);
        return Built(IndexDdlOperation.Reorganize, statement, qt, rollback, null);
    }

    /// <summary>
    /// UPDATE STATISTICS [db].[schema].[table] [index]; three-part, so it does not depend on the
    /// session's database (the two-part form gave Msg 2706 from master, critic C5). With
    /// <paramref name="fullScan"/>: <c>([stat]) WITH FULLSCAN</c>. A plain update never repeats NORECOMPUTE, which also
    /// turns automatic update back on for a statistic created with NORECOMPUTE (PROVED on 16.0.4275.2, lane
    /// must set the flag again: the change plan's rollback of a NORECOMPUTE statistic (lane change-plan-1, so that
    /// rollback is built here and not as a second builder; census IndexDdlEmissionCensusTests).
    /// </summary>
    public static IndexScriptResult FormatUpdateStatistics(IndexTarget? target, string? index, bool fullScan = false, bool noRecompute = false)
    {
        if (!TryTarget(target, out var qt, out var why)) return IndexScriptResult.Refused(why);
        if (!TryQuote(index, "statistics", false, out var qi, out why)) return IndexScriptResult.Refused(why);

        var statement = (fullScan, noRecompute) switch
        {
            (true, true) => "UPDATE STATISTICS " + qt + " (" + qi + ") WITH FULLSCAN, NORECOMPUTE;",
            (true, false) => "UPDATE STATISTICS " + qt + " (" + qi + ") WITH FULLSCAN;",
            (false, true) => "UPDATE STATISTICS " + qt + " (" + qi + ") WITH NORECOMPUTE;",
            _ => "UPDATE STATISTICS " + qt + " " + qi + ";",
        };
        var rollback = IndexDdlGuardrails.FormatRollback(IndexDdlOperation.UpdateStatistics);
        return Built(IndexDdlOperation.UpdateStatistics, statement, qt, rollback, null);
    }

    /// <summary>
    /// The plan viewer's CREATE, from the JS spec, as an {OPTION} template. The preview and the
    /// execution both call this, so they share one builder.
    /// </summary>
    public static IndexScriptResult FormatSuggestedIndex(SuggestedIndexSpec? spec)
    {
        if (spec is null) return IndexScriptResult.Refused("No index suggestion was supplied.");
        return FormatCreateIndex(
            new IndexTarget(spec.Database, spec.Schema, spec.Table),
            spec.KeyColumns, spec.IncludeColumns, indexName: null, withOptionsTemplate: true);
    }

    // ── internals ──────────────────────────────────────────────────────────────────────────────

    private static bool TryTarget(IndexTarget? target, out string qualified, out string why)
    {
        qualified = ""; why = "";
        if (target is null || string.IsNullOrWhiteSpace(target.Database))
        {
            why = "The database is not known, so no script is offered: a statement that names no database runs in whichever database the session is in.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(target.Schema))
        {
            why = "The schema is not known (this login may not be able to see the object), so no script is offered.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(target.Table))
        {
            why = "The table is not known (this login may not be able to see the object), so no script is offered.";
            return false;
        }
        if (!TryQuote(target.Database, "database", false, out var d, out why)) return false;
        if (!TryQuote(target.Schema, "schema", false, out var s, out why)) return false;
        if (!TryQuote(target.Table, "table", false, out var t, out why)) return false;
        qualified = d + "." + s + "." + t;
        return true;
    }

    private static bool TryQuote([NotNullWhen(true)] string? name, string what, bool optionsTemplate, out string quoted, out string why)
    {
        quoted = "";
        if (!IsQuotable(name, out var reason))
        {
            why = $"The {what} name cannot be put in a script: {reason}. No script is offered.";
            return false;
        }
        if (optionsTemplate && (name!.Contains('{') || name.Contains('}')))
        {
            why = $"The {what} name holds a brace, which the plan viewer's option substitution would rewrite. No script is offered here; copy the names and write it yourself.";
            return false;
        }
        why = "";
        quoted = QuoteName(name!);
        return true;
    }

    private static IndexScriptResult Built(IndexDdlOperation op, string statement, string qualifiedTarget, string rollback, IndexFacts? facts)
        => IndexScriptResult.Success(new IndexScript(
            op,
            statement,
            qualifiedTarget,
            IndexDdlGuardrails.FormatHeader(op, qualifiedTarget, rollback, facts),
            IndexDdlGuardrails.FormatAdvice(op, qualifiedTarget, rollback, facts),
            rollback));
}

/// <summary>
/// THE guardrail text (I-5), ONE definition per operation: prerequisites, impact (locks, rebuilds, what
/// changes for readers and writers), the conditions SQLTriage checked, and the rollback. Rendered three
/// ways: T-SQL comment lines (<see cref="FormatHeader"/>), plain prose (<see cref="FormatAdvice"/>), and
/// nothing at all inside <see cref="IndexScript.Statement"/>. Voice: "may", no promises, no verdicts.
///
/// <para>The lock and reset facts are read from the vendor documentation, not measured here (brief P15,
/// critic C15), which is why every one of them says "may".</para>
/// </summary>
public static class IndexDdlGuardrails
{
    /// <summary>The statement shown in a confirm dialog is cut here; the journal still holds all of it.</summary>
    public const int ConfirmStatementCap = 1000;

    /// <summary>
    /// The rollback for an operation, where it is not a statement the builder can write (every
    /// operation but CREATE, whose rollback is the DROP of the name it created).
    /// </summary>
    public static string FormatRollback(IndexDdlOperation op) => op switch
    {
        IndexDdlOperation.Create => "Drop the index the statement created: DROP INDEX on the same name and table.",
        IndexDdlOperation.Drop => "Script the index definition before dropping it (for example SSMS: Script Index as CREATE To). SQLTriage keeps no copy of it.",
        IndexDdlOperation.Rebuild => "A completed REBUILD is not reversible. Cancelling it while it runs may roll the rebuild back.",
        IndexDdlOperation.Reorganize => "A REORGANIZE cannot be undone: a ROLLBACK does not reverse it. Stopping it keeps the work done so far.",
        _ => "A statistics update is not reversible; plans compiled after it use the new statistics.",
    };

    /// <summary>The four parts, for one operation on one target. The ONE definition every rendering reads.</summary>
    public static (string Prerequisites, string Impact, string Checked, string Rollback) FormatParts(
        IndexDdlOperation op, string target, string? rollback = null, IndexFacts? facts = null)
    {
        rollback ??= FormatRollback(op);
        const string quotedChecked = "SQLTriage checked that every name is quoted and that the target names its database, schema and table.";
        switch (op)
        {
            case IndexDdlOperation.Create:
                return (
                    $"Check that no existing index on {target} already has these key columns; a duplicate adds write cost with no read benefit.",
                    $"An offline build may hold a shared lock on {target} while it runs, so writers wait and readers continue. ONLINE = ON (Enterprise, Developer and Azure SQL only) may still take a short schema-modification lock at the end. Every new index may add write cost to INSERT, UPDATE and DELETE on {target}.",
                    quotedChecked + " It did not check existing indexes, free space, edition or workload.",
                    rollback);
            case IndexDdlOperation.Drop:
                return (
                    FormatUsageSentence(facts) + " They do not include reads served by readable secondaries. They may also have reset when the database went offline, was detached or auto-closed, and on some SQL 2014 builds after an index rebuild. Check every replica and a full business cycle before dropping.",
                    $"Dropping an index may hold a schema-modification lock on {target} while it runs; readers and writers wait. Queries or plan guides that name this index in a hint may fail with Msg 308.",
                    quotedChecked + " From the catalog facts it read, it also checked that this index is not a primary key, not unique, not a unique constraint and not clustered.",
                    rollback);
            case IndexDdlOperation.Rebuild:
                return (
                    "Run it in a maintenance window. A REBUILD also updates the index's statistics.",
                    $"An offline REBUILD may block writers on {target} for its whole duration, and readers too when the index is clustered. ONLINE = ON (Enterprise, Developer and Azure SQL only) may still take a short schema-modification lock at the start and the end.",
                    quotedChecked + " The choice of REBUILD follows the fragmentation figure it read; it did not check edition, free space or workload.",
                    rollback);
            case IndexDdlOperation.Reorganize:
                return (
                    "A REORGANIZE does not update statistics; update them afterwards where this script does not.",
                    $"REORGANIZE runs online and may be stopped at any point with the work done so far kept. It may still add log and I/O load on {target} while it runs.",
                    quotedChecked + " The choice of REORGANIZE follows the fragmentation figure it read.",
                    rollback);
            default:
                return (
                    "Run it in a quiet period on a large table: it reads the index to rebuild the statistics.",
                    $"Updating statistics may cause plans that read {target} to recompile.",
                    quotedChecked,
                    rollback);
        }
    }

    private static string FormatUsageSentence(IndexFacts? facts)
    {
        var since = facts?.UsageSince is DateTime t
            ? $"since {t:yyyy-MM-dd HH:mm} (the instance start time, server clock)"
            : "since a start time this run did not read";
        if (facts?.Reads is long r && facts.Writes is long w)
            return $"The usage figures ({w:N0} writes, {r:N0} reads) count activity on this replica {since}.";
        return $"The usage figures count activity on this replica {since}.";
    }

    /// <summary>The guardrail as T-SQL comment lines, one part per line, for copy and download.</summary>
    public static string FormatHeader(IndexDdlOperation op, string target, string? rollback = null, IndexFacts? facts = null)
    {
        var p = FormatParts(op, target, rollback, facts);
        return string.Join("\n", new[]
        {
            $"-- SQLTriage {OperationLabel(op)} script. Review it before running; SQLTriage has not run it.",
            "-- Prerequisites: " + p.Prerequisites,
            "-- Impact: " + p.Impact,
            "-- Checked: " + p.Checked,
            "-- Rollback: " + p.Rollback,
        });
    }

    /// <summary>The same guardrail as one plain paragraph, for UI advice beside a copy button.</summary>
    public static string FormatAdvice(IndexDdlOperation op, string target, string? rollback = null, IndexFacts? facts = null)
    {
        var p = FormatParts(op, target, rollback, facts);
        return $"Prerequisites: {p.Prerequisites} Impact: {p.Impact} Checked: {p.Checked} Rollback: {p.Rollback}";
    }

    /// <summary>
    /// The plan viewer's confirmation text (I-6): the statement (capped at
    /// <see cref="ConfirmStatementCap"/> characters, and saying so), the prerequisites, what it locks,
    /// the rollback, and that the statement is journaled before it runs.
    /// </summary>
    public static string FormatExecuteConfirmPrompt(IndexScript script, string statement, string? server)
    {
        var p = FormatParts(script.Operation, script.Target, script.Rollback);
        var shown = statement.Length > ConfirmStatementCap
            ? statement.Substring(0, ConfirmStatementCap) + "\n(shortened for this dialog; the full statement is journaled)"
            : statement;
        return $"Run this {OperationLabel(script.Operation)} on {(string.IsNullOrWhiteSpace(server) ? "the connected server" : server)}?\n\n"
             + shown + "\n\n"
             + "Prerequisites: " + p.Prerequisites + "\n\n"
             + "What it locks: " + p.Impact + "\n\n"
             + "Rollback: " + p.Rollback + "\n\n"
             + "The statement is journaled before it runs. Cancel runs nothing.";
    }

    private static string OperationLabel(IndexDdlOperation op) => op switch
    {
        IndexDdlOperation.Create => "CREATE INDEX",
        IndexDdlOperation.Drop => "DROP INDEX",
        IndexDdlOperation.Rebuild => "ALTER INDEX REBUILD",
        IndexDdlOperation.Reorganize => "ALTER INDEX REORGANIZE",
        _ => "UPDATE STATISTICS",
    };
}
