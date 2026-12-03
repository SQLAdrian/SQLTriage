/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// G6 (lane server-config-apply-record, 2026-09-29): I6 for the whole SET of shipped SQL, not just the
/// Server Configuration script. No shipped .sql the product can hand a user changes or removes an
/// existing Agent operator, and none holds an operator address as a literal. A client's operators had
/// their addresses overwritten by the Server Configuration apply; a shipped Best Practice script did the
/// same (delete one operator, overwrite and rename another, create a vendor operator) and mailed a
/// server registration, a machine key and weekly reports to a vendor address.
///
/// <para>THE SET is read from the MSBuild item tree of <c>SQLTriage.csproj</c> (XML, not a folder glob):
/// every <c>None Update</c> and <c>Content Include</c> item naming one .sql file. Measured 2026-09-29:
/// 17; 18 from 2026-09-30 (the Server Configuration review script). The one wildcard item that could ship .sql (<c>Content Include="Deploy\**"</c>) excludes the two
/// folders that hold every Deploy .sql (65 of 65), so it ships none; it is not expanded here.</para>
///
/// <para>Each file is parsed with ScriptDom and checked: (a) zero EXECs of <c>sp_update_operator</c> or
/// <c>sp_delete_operator</c>; (b) every <c>@name</c> and <c>@email_address</c> passed to
/// <c>sp_add_operator</c> is a variable, and so is every parameter that names an operator on any procedure
/// (<c>@notify_email_operator_name</c>, <c>@operator_name</c>, <c>@failsafeoperator</c> and the rest; gate 1
/// G-4, 2026-09-30). (a) and (b) are the STRUCTURAL guarantee. (c) no string literal
/// holds an e-mail address, except the allow-list below, every entry of which must still be found. (c) matches CHARACTERS
/// inside literals, so it is a TRIPWIRE for addresses, not a guarantee. Client names are commercial and
/// never enter this repo, so there is no name deny-list: (b) is what keeps a literal operator name out.</para>
///
/// <para>A file that does not parse FAILS, unless it is on the exclusion list with a reason (its length is
/// not pinned; the parsed count is checked against the item tree less the list), and an excluded file still gets the
/// character tripwire for (a) and (c).</para>
///
/// <para>Reads SOURCE files, so it runs in BOTH profiles.</para>
/// </summary>
public sealed class ShippedSqlOperatorCensusTests
{
    private static readonly Regex Email = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)+", RegexOptions.CultureInvariant);

    /// <summary>
    /// THE ALLOW-LIST: one entry per string literal that may hold an address, (file, address, why).
    /// string that starts at its line 86). Four entries (the fifth was added 2026-09-30, brief 4e U1; the Server
    /// Configuration alert text entry was removed 2026-11-06 by lane bundle-change-plan-residuals, when that text became
    /// the blank @AlertContactText parameter, G5c in ServerConfigOperatorCensusTests). Widening it is a
    /// ruling, never a silent edit. Two entries for the same file and address mean two literals. Every entry must still
    /// be found (the stale check in NoShippedScript_HoldsAnAddressLiteral_ExceptTheAllowList); the length is not pinned.
    /// </summary>
    private static readonly (string File, string Address, string Reason)[] AllowedAddresses =
    {
        (@"scripts\SQLDBA.ORG.sp_triage.sql", "adrian@sqldba.org",
            "the tool's own identity banner string (credits); not an operator address"),
        (@"scripts\stpChecklist_Seguranca.sql", "contato@fabriciolima.net",
            "a third-party author's own contact text in their checklist (first literal); not ours to change"),
        (@"scripts\stpChecklist_Seguranca.sql", "contato@fabriciolima.net",
            "the same author's contact text (second literal); not ours to change"),
        // Added 2026-09-30 by lane server-config-undo-tool (brief 4e U1), at its merge of dev main 098c08b4.
        (@"ConfigScripts\Review and Undo Last Apply.sql", "sqlalerts@sqldba.org",
            "the pre-fix apply's hard-coded address (the @AppliedAddress DECLARE default), used as a whole-address search "
            + "needle to find the operators that apply overwrote; not an operator address this script writes"),
    };

    /// <summary>(file, why it cannot be parsed). Internal: CostThresholdNoFixedValueCensusTests reuses this ONE list.</summary>
    internal static readonly (string File, string Reason)[] Unparseable =
    {
        (@"BPScripts\availibility group job step script replica check.sql",
            "a snippet file with a deliberate break marker (\"break code here!!!\") after its first GO; it is not a runnable script"),
    };

    internal static List<string> ShippedSqlFiles()
    {
        var csproj = XDocument.Load(Path.Combine(FrkContractTests.RepoRoot(), "SQLTriage.csproj"));
        return csproj.Descendants()
            .Where(e => e.Name.LocalName is "None" or "Content")
            .Select(e => (string?)e.Attribute("Update") ?? (string?)e.Attribute("Include"))
            .Where(v => v is not null && v.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) && !v.Contains('*'))
            .Select(v => v!.Replace('/', '\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [Fact]
    public void TheShippedSet_IsReadFromTheProjectItemTree()
    {
        var files = ShippedSqlFiles();
        // 17 measured 2026-09-29; 18 from 2026-09-30, when lane server-config-undo-tool shipped
        // ConfigScripts\Review and Undo Last Apply.sql (a read-only review; its one address literal is on the allow-list).
        Assert.True(files.Count == 18,
            $"SQLTriage.csproj ships {files.Count} .sql files, not the 18 measured on 2026-09-30. A new shipped script must be "
            + "looked at by this census (and by the protected-config lists) before this number moves:\n  " + string.Join("\n  ", files));
        foreach (var f in files)
            Assert.True(File.Exists(Path.Combine(FrkContractTests.RepoRoot(), f)), "the csproj ships a file that is not there: " + f);
    }

    [Fact]
    public void NoShippedScript_ChangesOrRemovesAnOperator_OrPassesALiteralOperatorNameOrAddress()
    {
        var offenders = new List<string>();
        var parsed = 0;
        foreach (var file in ShippedSqlFiles())
        {
            var text = File.ReadAllText(Path.Combine(FrkContractTests.RepoRoot(), file));
            if (Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
            {
                // TRIPWIRE for an excluded file: characters only.
                if (Regex.IsMatch(text, @"\bsp_(update|delete)_operator\b", RegexOptions.IgnoreCase))
                    offenders.Add($"{file} (unparsed): names sp_update_operator or sp_delete_operator");
                continue;
            }

            var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out var errors);
            Assert.True(errors.Count == 0, $"{file} does not parse ({errors.Count} errors, first at line {errors.FirstOrDefault()?.Line}: "
                + $"{errors.FirstOrDefault()?.Message}). Fix it, or add it to the exclusion list with a reason.");
            parsed++;

            var v = new OperatorCallVisitor();
            fragment.Accept(v);
            foreach (var call in v.Calls)
            {
                var proc = ServerConfigScriptCensus.ProcName(call)!;
                if (proc.Equals("sp_update_operator", StringComparison.OrdinalIgnoreCase)
                    || proc.Equals("sp_delete_operator", StringComparison.OrdinalIgnoreCase))
                    offenders.Add($"{file}:{call.StartLine}: EXEC {proc}");
                if (proc.Equals("sp_add_operator", StringComparison.OrdinalIgnoreCase))
                    foreach (var arg in new[] { "@name", "@email_address" })
                        if (ServerConfigScriptCensus.Param(call, arg) is { } value && value is not VariableReference)
                            offenders.Add($"{file}:{call.StartLine}: sp_add_operator {arg} is a literal");
            }

            // (b), widened (gate 1, G-4, 2026-09-30): EVERY parameter that names an operator, on ANY
            // procedure (a job notification, an alert notification, the fail-safe operator), is a variable.
            // A literal there names an operator the client never chose (the vendor SQLDBA, removed by C4 and V5).
            var all = new AllExecVisitor();
            fragment.Accept(all);
            foreach (var call in all.Calls)
                foreach (var p in ServerConfigScriptCensus.Params(call))
                    if (p.Variable is not null && OperatorNamingParameters.Contains(p.Variable.Name)
                        && p.ParameterValue is not VariableReference)
                        offenders.Add($"{file}:{call.StartLine}: {ServerConfigScriptCensus.ProcName(call)} {p.Variable.Name} is a literal");
        }

        Assert.Equal(ShippedSqlFiles().Count - Unparseable.Length, parsed);
        Assert.True(offenders.Count == 0, "I6: a shipped script changes, removes or hard-codes an operator:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void NoShippedScript_HoldsAnAddressLiteral_ExceptTheAllowList()
    {
        var found = new List<(string File, string Address, int Line)>();
        foreach (var file in ShippedSqlFiles())
        {
            var text = File.ReadAllText(Path.Combine(FrkContractTests.RepoRoot(), file));
            if (Unparseable.Any(u => u.File.Equals(file, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (Match m in Email.Matches(text)) found.Add((file, m.Value, 0));   // tripwire: whole text
                continue;
            }
            var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(text), out _);
            var v = new LiteralVisitor();
            fragment.Accept(v);
            foreach (var lit in v.Literals)
                foreach (Match m in Email.Matches(lit.Value))
                    found.Add((file, m.Value, lit.StartLine));
        }

        var unexpected = new List<string>();
        foreach (var group in found.GroupBy(f => (f.File, f.Address)))
        {
            var allowed = AllowedAddresses.Count(a =>
                a.File.Equals(group.Key.File, StringComparison.OrdinalIgnoreCase)
                && a.Address.Equals(group.Key.Address, StringComparison.OrdinalIgnoreCase));
            if (group.Count() != allowed)
                unexpected.Add($"{group.Key.File}: {group.Key.Address} x{group.Count()} (lines {string.Join(", ", group.Select(g => g.Line))})");
        }
        Assert.True(unexpected.Count == 0,
            "A shipped script holds an e-mail address as a literal. Make it a variable with an empty default, or, if it truly "
            + "must stay, add it to the allow-list with a reason (a ruling, not a silent widening):\n  " + string.Join("\n  ", unexpected));

        // The stale check (replaces the pinned literal count): every allow-list (file, address) pair is still found.
        // Together with the per-group count above, a removed literal goes red here, an added one goes red above.
        var stale = AllowedAddresses
            .Where(a => !found.Any(f => f.File.Equals(a.File, StringComparison.OrdinalIgnoreCase)
                                      && f.Address.Equals(a.Address, StringComparison.OrdinalIgnoreCase)))
            .Select(a => $"{a.File}: {a.Address}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.True(stale.Count == 0,
            "Allow-list entries no longer found in any shipped script (delete them):\n  " + string.Join("\n  ", stale));
    }

    /// <summary>Parameters that name an Agent operator, on any procedure (G-4). Same set as the Server
    /// Configuration census G7, less <c>@name</c>, which names an operator only on the operator procedures
    /// (checked above).</summary>
    private static readonly HashSet<string> OperatorNamingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "@operator_name", "@notify_email_operator_name", "@notify_page_operator_name",
        "@notify_netsend_operator_name", "@failsafeoperator",
    };

    private sealed class AllExecVisitor : TSqlFragmentVisitor
    {
        public readonly List<ExecuteStatement> Calls = new();
        public override void Visit(ExecuteStatement node) => Calls.Add(node);
    }

    private sealed class OperatorCallVisitor : TSqlFragmentVisitor
    {
        public readonly List<ExecuteStatement> Calls = new();
        public override void Visit(ExecuteStatement node)
        {
            var name = ServerConfigScriptCensus.ProcName(node);
            if (name is not null && name.Contains("operator", StringComparison.OrdinalIgnoreCase)) Calls.Add(node);
        }
    }

    private sealed class LiteralVisitor : TSqlFragmentVisitor
    {
        public readonly List<StringLiteral> Literals = new();
        public override void Visit(StringLiteral node) => Literals.Add(node);
    }
}
