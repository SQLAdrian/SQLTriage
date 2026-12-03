/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace SQLTriage.Tests;

/// <summary>
/// S7-d (lane server-config-apply-record, 2026-09-30, verifier finding V7): the shipped Best Practice
/// script <c>WeeklyReportSchedule.sql</c> changes nothing mail-related when the mail settings at its top
/// are empty, and it never replaces an existing SQL Agent mail profile. Before, with every setting empty,
/// it still switched on Database Mail XPs and set the Agent mail profile to a profile it had not created,
/// replacing the client's own.
///
/// <para>Read from STRUCTURE (ScriptDom over the whole file; the script is never run, by rule):
/// (a) every EXEC that changes a mail setting (<c>sp_configure 'Database Mail XPs'</c>, any
/// <c>sysmail_*</c> procedure except the read-only <c>sysmail_help_*</c>, any
/// <c>sp_set_sqlagent_properties</c>) sits under an IF whose predicate reads a mail setting
/// (<c>#WeeklyReportSettings</c>, <c>@AnyMailSetting</c>, <c>@MailFrom</c> or <c>@Testrecipients</c>). That
/// is a PROXY: it proves a setting is read on the path, not that the branch logic is right.
/// (b) every <c>sp_set_sqlagent_properties</c> that passes <c>@databasemail_profile</c> or
/// <c>@use_databasemail</c> sits in the THEN of an IF whose predicate reads <c>@AgentMailProfileNow</c> and
/// <c>@MailFrom</c>, and <c>@AgentMailProfileNow</c> is read first, by an <c>xp_instance_regread</c> of
/// <c>DatabaseMailProfile</c> (the value the app's own mail-chain probe reads).</para>
///
/// <para>Reads the SOURCE file, so it runs in BOTH profiles.</para>
/// </summary>
public sealed class WeeklyReportScheduleMailCensusTests
{
    private static readonly string[] MailSettingVariables = { "@AnyMailSetting", "@MailFrom", "@Testrecipients" };

    private static TSqlFragment Parse()
    {
        var path = Path.Combine(FrkContractTests.RepoRoot(), "BPScripts", "WeeklyReportSchedule.sql");
        var fragment = new TSql160Parser(initialQuotedIdentifiers: true).Parse(new StringReader(File.ReadAllText(path)), out var errors);
        Assert.Empty(errors);
        return fragment;
    }

    private static bool IsMailChange(ExecuteStatement e)
    {
        var proc = ServerConfigScriptCensus.ProcName(e);
        if (proc is null) return false;
        if (proc.Equals("sp_set_sqlagent_properties", StringComparison.OrdinalIgnoreCase)) return true;
        if (proc.StartsWith("sysmail_", StringComparison.OrdinalIgnoreCase)
            && !proc.StartsWith("sysmail_help_", StringComparison.OrdinalIgnoreCase)) return true;
        if (proc.Equals("sp_configure", StringComparison.OrdinalIgnoreCase))
        {
            var first = ServerConfigScriptCensus.Params(e).FirstOrDefault()?.ParameterValue;
            return ServerConfigScriptCensus.StringValue(first)?.Contains("Database Mail XPs", StringComparison.OrdinalIgnoreCase) == true;
        }
        return false;
    }

    private static bool ReadsAMailSetting(BooleanExpression? predicate) =>
        ServerConfigScriptCensus.ReadsTable(predicate, "#WeeklyReportSettings")
        || MailSettingVariables.Any(v => ServerConfigScriptCensus.ReadsVariable(predicate, v));

    [Fact]
    public void S7d_EveryMailChange_IsGatedOnAMailSetting()
    {
        var v = new Collector();
        Parse().Accept(v);
        var changes = v.Calls.Where(c => IsMailChange(c.Exec)).ToList();
        Assert.True(changes.Count >= 8, $"the census found {changes.Count} mail-changing EXECs, fewer than the 8 counted by reading the file on 2026-09-30: it measured the wrong thing");
        Assert.Contains(changes, c => ServerConfigScriptCensus.ProcName(c.Exec)!.Equals("sp_configure", StringComparison.OrdinalIgnoreCase));

        var ungated = changes.Where(c => !c.Ifs.Any(f => ReadsAMailSetting(f.If.Predicate)))
            .Select(c => $"line {c.Exec.StartLine}: {ServerConfigScriptCensus.ProcName(c.Exec)}").ToList();
        Assert.True(ungated.Count == 0,
            "With every mail setting empty the script must change nothing mail-related (S7-d). These run whatever the settings say:\n  "
            + string.Join("\n  ", ungated));
    }

    [Fact]
    public void S7d_TheAgentMailProfile_IsSetOnlyWhenNoneIsSet_AndAnAddressWasGiven()
    {
        var fragment = Parse();
        var v = new Collector();
        fragment.Accept(v);

        var sets = v.Calls.Where(c =>
                string.Equals(ServerConfigScriptCensus.ProcName(c.Exec), "sp_set_sqlagent_properties", StringComparison.OrdinalIgnoreCase)
                && (ServerConfigScriptCensus.Param(c.Exec, "@databasemail_profile") is not null
                    || ServerConfigScriptCensus.Param(c.Exec, "@use_databasemail") is not null))
            .ToList();
        var set = Assert.Single(sets);
        Assert.True(set.Ifs.Any(f => f.InThen
                                     && ServerConfigScriptCensus.ReadsVariable(f.If.Predicate, "@AgentMailProfileNow")
                                     && ServerConfigScriptCensus.ReadsVariable(f.If.Predicate, "@MailFrom")),
            $"line {set.Exec.StartLine}: the Agent mail profile must be set only in the THEN of an IF that reads the current profile "
            + "(@AgentMailProfileNow) and the mail-from address (@MailFrom)");

        var reads = v.Calls.Where(c =>
                string.Equals(ServerConfigScriptCensus.ProcName(c.Exec), "xp_instance_regread", StringComparison.OrdinalIgnoreCase)
                && ServerConfigScriptCensus.Params(c.Exec).Any(p => ServerConfigScriptCensus.StringValue(p.ParameterValue) == "DatabaseMailProfile")
                && ServerConfigScriptCensus.Params(c.Exec).Any(p => p.IsOutput && p.ParameterValue is VariableReference r
                    && r.Name.Equals("@AgentMailProfileNow", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var read = Assert.Single(reads);
        Assert.True(read.Exec.StartOffset < set.Exec.StartOffset, "the current Agent mail profile must be read before it can be set");
    }

    private sealed record Call(ExecuteStatement Exec, List<ServerConfigScriptCensus.IfFrame> Ifs);

    private sealed class Collector : ServerConfigScriptCensus.PathVisitor
    {
        public readonly List<Call> Calls = new();
        public override void Visit(ExecuteStatement node) => Calls.Add(new Call(node, Ifs.ToList()));
    }
}
