/* In the name of God, the Merciful, the Compassionate */

// ── IndexDdl, offline (lane index-ddl-guardrails, 2026-10-07) ────────────────────────────────
//
// The one index DDL builder (Data/Services/IndexDdl.cs) and its guardrail text, asserted as EXACT TEXT
// over an awkward-name fixture: ']' in every part, '&', '<', a space, the reserved word select, Unicode,
// an embedded quote, a 128-character name and a 129-character one. Whether the text PARSES is
// IndexDdlParseLiveTests' job (armed, PARSEONLY on real instances); whether it names the RIGHT object is
// IndexDdlListMembershipLiveTests' (armed, executed on AG2). These tests pin the text those two run.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>The awkward names every IndexDdl test and both live classes render.</summary>
internal static class IndexDdlFixtures
{
    internal const string Database = "iddl]probe";
    internal const string Schema = "s]x";
    internal const string Table = "Ord we]ird";
    internal const string IndexName = "NX]q &<ü>";
    internal static readonly string[] Keys = { "a]b", "select" };
    internal static readonly string[] Includes = { "R&D", "<x>", "Ünï cødé", "O'Brien" };

    internal const string QuotedTarget = "[iddl]]probe].[s]]x].[Ord we]]ird]";
    internal const string QuotedIndex = "[NX]]q &<ü>]";

    internal static readonly string Name128 = new string('n', 128);
    internal static readonly string Name129 = new string('n', 129);

    internal static IndexTarget Target => new(Database, Schema, Table);

    internal static readonly IndexFacts PlainNonclustered = new(IsPrimaryKey: false, IsUnique: false, IsUniqueConstraint: false, IsClustered: false);

    /// <summary>Every builder over the fixture, as (label, result). The live classes run exactly these.</summary>
    internal static IEnumerable<(string Label, IndexScriptResult Result)> EveryShape()
    {
        yield return ("create-include", IndexDdl.FormatCreateIndex(Target, Keys, Includes, IndexName));
        yield return ("create-no-include", IndexDdl.FormatCreateIndex(Target, Keys, null, IndexName));
        yield return ("create-generated-name", IndexDdl.FormatCreateIndex(Target, Keys, Includes));
        yield return ("create-128-name", IndexDdl.FormatCreateIndex(Target, Keys, Includes, Name128));
        yield return ("drop", IndexDdl.FormatDropIndex(Target, IndexName, PlainNonclustered));
        yield return ("rebuild", IndexDdl.FormatRebuild(Target, IndexName));
        yield return ("rebuild-online-sort", IndexDdl.FormatRebuild(Target, IndexName, online: true, sortInTempDb: true));
        yield return ("reorganize", IndexDdl.FormatReorganize(Target, IndexName));
        yield return ("update-statistics", IndexDdl.FormatUpdateStatistics(Target, IndexName));
        yield return ("update-statistics-fullscan-norecompute", IndexDdl.FormatUpdateStatistics(Target, IndexName, fullScan: true, noRecompute: true));
    }

    /// <summary>The executable statements of <see cref="EveryShape"/>, plus the plan-viewer template after substitution.</summary>
    internal static IEnumerable<(string Label, string Statement)> EveryStatement()
    {
        foreach (var (label, r) in EveryShape())
        {
            r.Ok.Should().BeTrue($"{label} must build over the fixture: {r.RefusalText}");
            yield return (label, r.Script!.Statement);
        }
        var template = IndexDdl.FormatSuggestedIndex(new SuggestedIndexSpec
        {
            Database = Database, Schema = Schema, Table = Table,
            KeyColumns = Keys.ToList(), IncludeColumns = Includes.ToList(),
        });
        template.Ok.Should().BeTrue(template.RefusalText);
        foreach (var (tag, options) in TemplateOptions)
            yield return ("plan-viewer-template-" + tag, IndexOptionSubstitution.Apply(template.Script!.Statement, options));
    }

    /// <summary>
    /// The plan viewer's option combinations the live parse runs. RESUMABLE on CREATE INDEX and
    /// OPTIMIZE_FOR_SEQUENTIAL_KEY are SQL Server 2019 (major 15) syntax: PROVED Msg 155 under PARSEONLY on
    /// 14.0 (OLD2017) by this lane's builder, lc-1. <see cref="RequiresMajor15"/> names those two.
    /// </summary>
    internal static readonly (string Tag, IndexOptions Options)[] TemplateOptions =
    {
        ("offline-plain", new IndexOptions(false, true, false, 8, "NONE", false)),
        ("online-page", new IndexOptions(true, false, false, 1, "PAGE", false)),
        ("online-resumable", new IndexOptions(true, false, true, 8, "NONE", false)),
        ("online-resumable-sorttempdb", new IndexOptions(true, true, true, 8, "NONE", false)),
        // The modal's defaults after the 2026-10-07 narrowing (QueryPlanModal.CanUseResumable is false while
        // SORT_IN_TEMPDB is on, so CurrentIndexOptions withholds RESUMABLE): must parse on every target.
        ("default-after-resumable-narrowing", new IndexOptions(true, true, false, 8, "NONE", false)),
        ("seqkey", new IndexOptions(false, false, false, 0, "ROW", true)),
    };

    /// <summary>The template labels whose syntax needs SQL Server 2019+ (major version 15).</summary>
    internal static readonly string[] RequiresMajor15 = { "plan-viewer-template-online-resumable", "plan-viewer-template-seqkey" };

    /// <summary>
    /// Option combinations SQL Server REFUSES at parse time on 2019+ (major 15), with the error it raises.
    /// RESUMABLE = ON with SORT_IN_TEMPDB = ON: Msg 11438 under PARSEONLY on .\new2022 (16.x), PROVED by this
    /// lane's builder, lc-3, with the plan viewer's DEFAULT options (ONLINE, SORT_IN_TEMPDB and RESUMABLE all
    /// ticked). Asserted here as SQL Server's rule, which QueryPlanModal.CanUseResumable must respect: the
    /// plan viewer may never emit one of these. Below major 15 the RESUMABLE clause itself is a syntax error.
    /// </summary>
    internal static readonly Dictionary<string, int> RejectedFromMajor15 = new()
    {
        ["plan-viewer-template-online-resumable-sorttempdb"] = 11438,
    };

    /// <summary>The verbatim pre-fix Index Analysis text (brief P2/P3): Msg 102 on 2017 and 2022.</summary>
    internal const string PreFixMissingIndexScript = "CREATE NONCLUSTERED INDEX IX_MTab_A, B ON [dbo].[MTab] ([A], [B])";
}

public class IndexDdlTests
{
    private static readonly IndexTarget T = IndexDdlFixtures.Target;

    // ── QuoteName / UnquoteIdentifier ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("x", "[x]")]
    [InlineData("x]", "[x]]]")]
    [InlineData("a]]b", "[a]]]]b]")]
    [InlineData("R&D", "[R&D]")]
    [InlineData("<x>", "[<x>]")]
    [InlineData("Ünï cødé", "[Ünï cødé]")]
    [InlineData("select", "[select]")]
    [InlineData("O'Brien", "[O'Brien]")]
    public void QuoteName_brackets_and_doubles_every_closing_bracket(string name, string expected)
        => IndexDdl.QuoteName(name).Should().Be(expected);

    [Fact]
    public void QuoteName_accepts_128_characters_and_refuses_129_empty_and_control_characters()
    {
        IndexDdl.QuoteName(IndexDdlFixtures.Name128).Should().Be("[" + IndexDdlFixtures.Name128 + "]");
        foreach (var bad in new[] { IndexDdlFixtures.Name129, "", "a\nb", "a\rb" })
        {
            var act = () => IndexDdl.QuoteName(bad);
            act.Should().Throw<ArgumentException>($"'{bad.Replace("\n", "\\n").Replace("\r", "\\r")}' is not a quotable identifier");
            IndexDdl.IsQuotable(bad).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("[x]]]", "x]")]
    [InlineData("[a]]b]", "a]b")]
    [InlineData("[x]", "x")]
    [InlineData("plain", "plain")]
    [InlineData("[]]]", "]")]
    [InlineData("", "")]
    public void UnquoteIdentifier_strips_one_outer_pair_and_undoubles(string text, string expected)
        => IndexDdl.UnquoteIdentifier(text).Should().Be(expected);

    // ── Exact text, every operation ─────────────────────────────────────────────────────────

    [Fact]
    public void Create_is_exact_three_part_and_quotes_every_name()
    {
        var r = IndexDdl.FormatCreateIndex(T, IndexDdlFixtures.Keys, IndexDdlFixtures.Includes, IndexDdlFixtures.IndexName);
        r.Ok.Should().BeTrue(r.RefusalText);
        r.Script!.Statement.Should().Be(
            "CREATE NONCLUSTERED INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] ([a]]b], [select]) "
            + "INCLUDE ([R&D], [<x>], [Ünï cødé], [O'Brien]);");
        r.Script.Rollback.Should().Be("DROP INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird];");
        r.Script.Target.Should().Be(IndexDdlFixtures.QuotedTarget);

        IndexDdl.FormatCreateIndex(T, IndexDdlFixtures.Keys, null, IndexDdlFixtures.IndexName).Script!.Statement
            .Should().Be("CREATE NONCLUSTERED INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] ([a]]b], [select]);");
    }

    [Fact]
    public void Drop_is_exact_and_quotes_the_existing_index_name()
    {
        var r = IndexDdl.FormatDropIndex(T, IndexDdlFixtures.IndexName, IndexDdlFixtures.PlainNonclustered);
        r.Ok.Should().BeTrue(r.RefusalText);
        r.Script!.Statement.Should().Be("DROP INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird];");
    }

    [Fact]
    public void Rebuild_reorganize_and_update_statistics_are_exact_and_three_part()
    {
        IndexDdl.FormatRebuild(T, IndexDdlFixtures.IndexName).Script!.Statement
            .Should().Be("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REBUILD;");
        IndexDdl.FormatRebuild(T, IndexDdlFixtures.IndexName, online: true, sortInTempDb: true).Script!.Statement
            .Should().Be("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REBUILD WITH (ONLINE = ON, SORT_IN_TEMPDB = ON);");
        IndexDdl.FormatRebuild(T, IndexDdlFixtures.IndexName, sortInTempDb: true).Script!.Statement
            .Should().Be("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REBUILD WITH (SORT_IN_TEMPDB = ON);");
        IndexDdl.FormatReorganize(T, IndexDdlFixtures.IndexName).Script!.Statement
            .Should().Be("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REORGANIZE;");
        IndexDdl.FormatUpdateStatistics(T, IndexDdlFixtures.IndexName).Script!.Statement
            .Should().Be("UPDATE STATISTICS [iddl]]probe].[s]]x].[Ord we]]ird] [NX]]q &<ü>];");
        IndexDdl.FormatUpdateStatistics(T, IndexDdlFixtures.IndexName, fullScan: true, noRecompute: true).Script!.Statement
            .Should().Be("UPDATE STATISTICS [iddl]]probe].[s]]x].[Ord we]]ird] ([NX]]q &<ü>]) WITH FULLSCAN, NORECOMPUTE;");
    }

    [Fact]
    public void A_128_character_name_builds_and_a_129_character_name_is_refused_with_a_sentence()
    {
        IndexDdl.FormatCreateIndex(T, IndexDdlFixtures.Keys, null, IndexDdlFixtures.Name128).Ok.Should().BeTrue();
        foreach (var r in new[]
                 {
                     IndexDdl.FormatCreateIndex(T, IndexDdlFixtures.Keys, null, IndexDdlFixtures.Name129),
                     IndexDdl.FormatCreateIndex(T, new[] { IndexDdlFixtures.Name129 }),
                     IndexDdl.FormatDropIndex(T, IndexDdlFixtures.Name129, IndexDdlFixtures.PlainNonclustered),
                     IndexDdl.FormatRebuild(new IndexTarget(IndexDdlFixtures.Name129, "s", "t"), "ix"),
                 })
        {
            r.Ok.Should().BeFalse();
            r.Script.Should().BeNull();
            r.RefusalText.Should().Contain("128");
        }
    }

    // ── I-2: three-part always, or a refusal ────────────────────────────────────────────────

    [Fact]
    public void Every_statement_targets_three_bracketed_parts()
    {
        foreach (var (label, r) in IndexDdlFixtures.EveryShape())
        {
            r.Ok.Should().BeTrue($"{label}: {r.RefusalText}");
            r.Script!.Statement.Should().Contain(IndexDdlFixtures.QuotedTarget, $"{label} names its database, schema and table");
        }
    }

    [Theory]
    [InlineData(null, "s", "t", "database")]
    [InlineData("", "s", "t", "database")]
    [InlineData("db", null, "t", "schema")]
    [InlineData("db", " ", "t", "schema")]
    [InlineData("db", "s", null, "table")]
    public void A_missing_part_of_the_target_is_a_refusal_not_a_guess(string? db, string? schema, string? table, string named)
    {
        var target = new IndexTarget(db, schema, table);
        foreach (var r in new[]
                 {
                     IndexDdl.FormatCreateIndex(target, new[] { "c" }),
                     IndexDdl.FormatDropIndex(target, "ix", IndexDdlFixtures.PlainNonclustered),
                     IndexDdl.FormatRebuild(target, "ix"),
                     IndexDdl.FormatReorganize(target, "ix"),
                     IndexDdl.FormatUpdateStatistics(target, "ix"),
                 })
        {
            r.Ok.Should().BeFalse();
            r.RefusalText.Should().Contain(named);
        }
        IndexDdl.FormatCreateIndex(null, new[] { "c" }).Ok.Should().BeFalse();
    }

    [Fact]
    public void A_create_with_no_key_columns_is_refused()
    {
        IndexDdl.FormatCreateIndex(T, Array.Empty<string>()).RefusalText.Should().Contain("column list could not be read");
        IndexDdl.FormatCreateIndex(T, null).Ok.Should().BeFalse();
    }

    /// <summary>
    /// Fix round 1, VF-1. The Create definition is SHARED: Index Analysis (a DMV read), the remediation
    /// preview and the plan viewer's confirmation (a JS heuristic over the plan, which never reads the
    /// missing-index DMVs) all render it. So it may not name where the suggestion came from; until fix
    /// round 1 it said "the optimizer's missing-index statistics", false on the plan-viewer path.
    /// </summary>
    [Fact]
    public void The_shared_create_guardrail_names_no_source_for_the_suggestion()
    {
        var (prerequisites, _, _, _) = IndexDdlGuardrails.FormatParts(IndexDdlOperation.Create, IndexDdlFixtures.QuotedTarget);
        prerequisites.Should().Contain("Check that no existing index on", "haystack: this is the Create prerequisite");
        prerequisites.Should().NotContain("missing-index statistics").And.NotContain("restarts");
    }

    // ── I-4: no DROP for a key, a unique index or a clustered index; no DISABLE at all ─────

    [Theory]
    [InlineData(true, false, false, false, "primary key")]
    [InlineData(false, true, false, false, "unique index")]
    [InlineData(false, true, true, false, "unique constraint")]
    [InlineData(false, false, false, true, "clustered")]
    [InlineData(false, true, false, true, "unique")]
    public void Drop_refuses_a_key_a_unique_index_a_unique_constraint_and_a_clustered_index(
        bool pk, bool unique, bool uniqueConstraint, bool clustered, string named)
    {
        var r = IndexDdl.FormatDropIndex(T, "ix", new IndexFacts(pk, unique, uniqueConstraint, clustered));
        r.Ok.Should().BeFalse();
        r.Script.Should().BeNull();
        r.RefusalText.Should().Contain(named);
    }

    [Fact]
    public void Drop_refuses_when_the_facts_were_not_read()
        => IndexDdl.FormatDropIndex(T, "ix", null).Ok.Should().BeFalse();

    [Fact]
    public void The_remediation_rollback_facts_are_a_plain_nonclustered_index()
        => IndexDdl.FormatDropIndex(T, "ix", IndexFacts.CreatedByThisRemediation).Ok.Should().BeTrue();

    [Fact]
    public void There_is_no_disable_api()
    {
        var members = new[] { typeof(IndexDdl), typeof(IndexDdlGuardrails) }
            .SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => m.Name)
            .ToList();
        members.Should().Contain("FormatDropIndex", "haystack before needle: the reflection must see the real API");
        members.Should().NotContain(n => n.Contains("Disable", StringComparison.OrdinalIgnoreCase),
            "I-4: IndexDdl offers no DISABLE builder at all");
    }

    // ── I-3: the generated name ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_R3_07_column_list_input_gives_a_name_with_no_comma_or_space()
    {
        var name = IndexDdl.FormatIndexName("db", "dbo", "MTab", new[] { "[A], [B]" });
        name.Should().NotContain(",").And.NotContain(" ");
        IndexDdl.FormatCreateIndex(new IndexTarget("db", "dbo", "MTab"), new[] { "A", "B" }).Script!.Statement
            .Should().StartWith("CREATE NONCLUSTERED INDEX [IX_MTab_A_B_")
            .And.Contain(" ON [db].[dbo].[MTab] ([A], [B]);");
    }

    // ── I-5: the guardrail header and advice come from ONE definition ──────────────────────

    [Fact]
    public void Every_script_starts_with_the_guardrail_header_for_its_operation()
    {
        foreach (var (label, r) in IndexDdlFixtures.EveryShape())
        {
            var s = r.Script!;
            var facts = s.Operation == IndexDdlOperation.Drop ? IndexDdlFixtures.PlainNonclustered : null;
            var header = IndexDdlGuardrails.FormatHeader(s.Operation, s.Target, s.Rollback, facts);
            s.Header.Should().Be(header, $"{label}: the header is the shared definition, rendered as comments");
            s.Script.Should().StartWith(header + "\n", $"{label}: a copy or download carries the guardrail first");
            s.Script.Should().EndWith(s.Statement);
            s.Header.Split('\n').Should().OnlyContain(l => l.StartsWith("-- "), $"{label}: every header line is a T-SQL comment");
            foreach (var part in new[] { "Prerequisites: ", "Impact: ", "Checked: ", "Rollback: " })
            {
                s.Header.Should().Contain("-- " + part);
                s.AdviceText.Should().Contain(part);
            }
            s.AdviceText.Should().Be(IndexDdlGuardrails.FormatAdvice(s.Operation, s.Target, s.Rollback, facts));
        }
    }

    [Fact]
    public void A_statement_carries_no_comment_no_batch_separator_and_no_USE()
    {
        foreach (var (label, statement) in IndexDdlFixtures.EveryStatement())
        {
            statement.Should().NotContain("--", label);
            statement.Should().NotContain("/*", label);
            Regex.IsMatch(statement, @"\bGO\b", RegexOptions.IgnoreCase).Should().BeFalse(label);
            Regex.IsMatch(statement, @"\bUSE\s", RegexOptions.IgnoreCase).Should().BeFalse(label);
            statement.TrimEnd().Should().EndWith(";").And.NotEndWith(";;");
            statement.TrimEnd().TrimEnd(';').Should().NotContain(";", $"{label} is ONE statement");
        }
    }

    [Fact]
    public void The_guardrail_text_speaks_in_may_and_makes_no_promise()
    {
        foreach (var op in Enum.GetValues<IndexDdlOperation>())
        {
            var advice = IndexDdlGuardrails.FormatAdvice(op, IndexDdlFixtures.QuotedTarget, "rollback", IndexDdlFixtures.PlainNonclustered);
            foreach (var promise in new[] { "guarantee", "always safe", "is safe", "will not", "never blocks", "no impact" })
                advice.Should().NotContainEquivalentOf(promise, $"{op}: the guardrail states what may happen, not a promise");
        }
        IndexDdlGuardrails.FormatAdvice(IndexDdlOperation.Drop, "[d].[s].[t]", "r", IndexDdlFixtures.PlainNonclustered with
            {
                Reads = 0, Writes = 1234, UsageSince = new DateTime(2026, 10, 1, 9, 30, 0),
            })
            .Should().Contain("1,234 writes, 0 reads").And.Contain("since 2026-10-01 09:30")
            .And.Contain("readable secondaries").And.Contain("Msg 308");
    }

    // ── The plan viewer's template (C2): the guardrail never travels through the substitution ──

    [Fact]
    public void The_plan_viewer_template_substitutes_cleanly_and_keeps_the_guardrail_outside_it()
    {
        var r = IndexDdl.FormatSuggestedIndex(new SuggestedIndexSpec
        {
            Database = IndexDdlFixtures.Database, Schema = IndexDdlFixtures.Schema, Table = IndexDdlFixtures.Table,
            KeyColumns = IndexDdlFixtures.Keys.ToList(), IncludeColumns = IndexDdlFixtures.Includes.ToList(),
        });
        r.Ok.Should().BeTrue(r.RefusalText);
        var template = r.Script!.Statement;
        foreach (var name in IndexOptionSubstitution.PlaceholderNames) template.Should().Contain("{" + name + "}");
        template.Should().NotContain("--", "the header travels as its own field, never through Apply, which deletes every '--' line");

        var applied = IndexOptionSubstitution.Apply(template, new IndexOptions(true, true, true, 8, "NONE", true));
        applied.Should().StartWith("CREATE NONCLUSTERED INDEX [IX_Ordweird_ab_select_")
            .And.Contain(" ON [iddl]]probe].[s]]x].[Ord we]]ird] ([a]]b], [select]) INCLUDE ([R&D], [<x>], [Ünï cødé], [O'Brien]) WITH (ONLINE = ON");
        Regex.IsMatch(applied, @"\{[A-Z_]+\}").Should().BeFalse();
    }

    [Fact]
    public void A_brace_in_a_name_is_refused_only_in_the_options_template()
    {
        var spec = new SuggestedIndexSpec { Database = "db", Schema = "dbo", Table = "t", KeyColumns = new() { "x{MAXDOP}" } };
        IndexDdl.FormatSuggestedIndex(spec).RefusalText.Should().Contain("brace");
        IndexDdl.FormatCreateIndex(new IndexTarget("db", "dbo", "t"), new[] { "x{MAXDOP}" }).Ok.Should().BeTrue();
        IndexDdl.FormatSuggestedIndex(null).Ok.Should().BeFalse();
    }

    // ── S4: the index maintenance script (critic C5) ────────────────────────────────────────

    [Fact]
    public void The_maintenance_script_is_three_part_has_no_USE_or_GO_and_dedupes_partitions()
    {
        var sb = new System.Text.StringBuilder();
        var rows = new (string Schema, string Table, string Index, double Frag)[]
        {
            (IndexDdlFixtures.Schema, IndexDdlFixtures.Table, IndexDdlFixtures.IndexName, 12.0),
            (IndexDdlFixtures.Schema, IndexDdlFixtures.Table, IndexDdlFixtures.IndexName, 45.0), // a second partition of the same index
            (IndexDdlFixtures.Schema, IndexDdlFixtures.Table, "ix_reorg", 15.0),
        };
        var emitted = MaintenanceScriptService.AppendIndexMaintenance(sb, IndexDdlFixtures.Database, rows, 30, isEnterprise: false);
        var script = sb.ToString();

        emitted.Should().Be(2, "two distinct indexes, one of them read once per partition");
        Regex.IsMatch(script, @"\bUSE\s", RegexOptions.IgnoreCase).Should().BeFalse("no line may depend on database context");
        Regex.IsMatch(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase).Should().BeFalse();
        script.Should().Contain("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REBUILD WITH (SORT_IN_TEMPDB = ON);",
            "the maximum fragmentation across partitions decides, so REBUILD wins (critic C18)");
        script.Should().NotContain("ALTER INDEX [NX]]q &<ü>] ON [iddl]]probe].[s]]x].[Ord we]]ird] REORGANIZE;");
        script.Should().Contain("ALTER INDEX [ix_reorg] ON [iddl]]probe].[s]]x].[Ord we]]ird] REORGANIZE;");
        script.Should().Contain("UPDATE STATISTICS [iddl]]probe].[s]]x].[Ord we]]ird] [ix_reorg];",
            "the REORGANIZE companion is three-part (two-part gave Msg 2706 from master, critic C5)");
        var statements = script.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l.StartsWith("ALTER INDEX", StringComparison.Ordinal) || l.StartsWith("UPDATE STATISTICS", StringComparison.Ordinal))
            .ToList();
        statements.Should().HaveCount(3);
        statements.Should().OnlyContain(l => l.Contains(IndexDdlFixtures.QuotedTarget), "every statement names its database, schema and table");

        var enterprise = new System.Text.StringBuilder();
        MaintenanceScriptService.AppendIndexMaintenance(enterprise, "db", new[] { ("dbo", "t", "ix", 50.0) }, 30, isEnterprise: true);
        enterprise.ToString().Should().Contain("ALTER INDEX [ix] ON [db].[dbo].[t] REBUILD WITH (ONLINE = ON, SORT_IN_TEMPDB = ON);");
    }

    /// <summary>
    /// TRIPWIRE (character scan of the source): GenerateIndexMaintenanceScriptAsync emits no USE and no GO.
    /// The structural half is the fact above, over the helper that writes every statement.
    /// </summary>
    [Fact]
    public void Tripwire_the_maintenance_script_method_emits_no_USE_or_GO()
    {
        var src = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "MaintenanceScriptService.cs"));
        var start = src.IndexOf("public async Task<MaintenanceScript> GenerateIndexMaintenanceScriptAsync(", StringComparison.Ordinal);
        var end = src.IndexOf("public async Task<MaintenanceScript> GenerateStatisticsUpdateScriptAsync(", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        end.Should().BeGreaterThan(start);
        var body = src.Substring(start, end - start);
        body.Should().NotContain("\"USE [").And.NotContain("AppendLine(\"GO\")");
    }

    [Fact]
    public void The_confirm_prompt_states_prerequisites_locks_rollback_and_journaling_and_caps_the_statement()
    {
        var r = IndexDdl.FormatCreateIndex(T, IndexDdlFixtures.Keys, null, IndexDdlFixtures.IndexName);
        var prompt = IndexDdlGuardrails.FormatExecuteConfirmPrompt(r.Script!, r.Script!.Statement, "SRV-PROBE");
        prompt.Should().Contain("SRV-PROBE").And.Contain(r.Script.Statement)
            .And.Contain("Prerequisites: ").And.Contain("What it locks: ").And.Contain("Rollback: " + r.Script.Rollback)
            .And.Contain("journaled before it runs");

        var longStatement = r.Script.Statement + new string(' ', 3000) + "X";
        var capped = IndexDdlGuardrails.FormatExecuteConfirmPrompt(r.Script, longStatement, "SRV-PROBE");
        capped.Should().Contain("shortened for this dialog").And.NotContain(" X\n");
        capped.Length.Should().BeLessThan(longStatement.Length);
    }
}
