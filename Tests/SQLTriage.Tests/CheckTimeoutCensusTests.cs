/* In the name of God, the Merciful, the Compassionate */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Configuration;
using SQLTriage.Data;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// I3 one timeout (lane bundle-client-reported-sqltriage-bugs, D4): on the check-path files, every
    /// <c>CommandTimeout</c> assignment reads <see cref="CheckTimeout.Resolve"/> or is a row of <see cref="AllowList"/>
    /// with its reason. STRUCTURAL: each file is parsed with Roslyn and every <see cref="AssignmentExpressionSyntax"/>
    /// whose left side is the simple name <c>CommandTimeout</c> is enumerated, which covers both <c>cmd.CommandTimeout = x</c>
    /// and an object initializer <c>{ CommandTimeout = x }</c>. A site is keyed by file, enclosing member and the
    /// right-hand expression's text, so putting <c>30</c> back in the check method is a new key and fails.
    ///
    /// <para>Scope: the files in <see cref="CheckPathFiles"/> (the check paths the lane's critic listed). A file outside
    /// that list is not read; widening the list is the way to add a path.</para>
    /// </summary>
    public class CheckTimeoutCensusTests
    {
        private readonly ITestOutputHelper _out;

        public CheckTimeoutCensusTests(ITestOutputHelper output) => _out = output;

        internal static readonly string[] CheckPathFiles =
        {
            "Data/CheckExecutionService.cs",
            "Data/Services/PlanProbe/PlanCacheReader.cs",
            "Data/HealthCheckService.cs",
            "Data/DiagnosticScriptRunner.cs",
            "Data/Services/SqlAssessmentService.cs",
            "Data/Services/RiskReport/LiveRiskAssessmentSource.cs",
        };

        /// <summary>Sites that keep their own timeout, keyed "file|member|right-hand side", each with its reason.</summary>
        internal static readonly (string Key, string Reason)[] AllowList =
        {
            ("Data/CheckExecutionService.cs|DetectEngineEditionAsync|10", "one SERVERPROPERTY probe before the checks, not a check"),
            ("Data/HealthCheckService.cs|ReadBatchAsync|CommandTimeoutSeconds", "the dashboard health batch (10 s), not an Audit Assessment check"),
            ("Data/DiagnosticScriptRunner.cs|ExecuteScriptAsync|30", "SELECT @@SPID before a diagnostic script, a probe"),
            ("Data/DiagnosticScriptRunner.cs|ExecuteScriptAsync|config.TimeoutSeconds", "each diagnostic script's own configured timeout (script-configurations.json), longer than a check"),
            ("Data/Services/SqlAssessmentService.cs|RunMissingIndexAuditAsync|30", "the missing-index audit's two DMV reads (the findings, then the column lists), not corpus checks"),
            ("Data/Services/SqlAssessmentService.cs|GetServerInfoAsync|30", "the server-identity header read, not a corpus check"),
            ("Data/Services/RiskReport/LiveRiskAssessmentSource.cs|LoadHeaderAsync|30", "reads the SQLDBA.ORG report views, not a check on the target"),
            ("Data/Services/RiskReport/LiveRiskAssessmentSource.cs|LoadRowsAsync|60", "reads the SQLDBA.ORG report views, not a check on the target"),
        };

        internal sealed record Site(string File, int Line, string Member, string Right, bool ReadsResolver)
        {
            public string Key => $"{File}|{Member}|{Right}";
        }

        internal static string EnclosingMember(SyntaxNode node)
        {
            foreach (var a in node.Ancestors())
            {
                switch (a)
                {
                    case LocalFunctionStatementSyntax lf: return lf.Identifier.Text;
                    case MethodDeclarationSyntax m: return m.Identifier.Text;
                    case ConstructorDeclarationSyntax c: return c.Identifier.Text;
                    case PropertyDeclarationSyntax p: return p.Identifier.Text;
                    case FieldDeclarationSyntax f: return string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.Text));
                }
            }
            return "?";
        }

        internal static bool IsResolverCall(ExpressionSyntax e) =>
            e is InvocationExpressionSyntax inv
            && inv.Expression is MemberAccessExpressionSyntax ma
            && ma.Name.Identifier.Text == nameof(CheckTimeout.Resolve)
            && ma.Expression.ToString() is "CheckTimeout" or "SQLTriage.Data.CheckTimeout";

        /// <summary>G11 (fix round 5): the default check timeout (60 s) is longer than QuickCheckRunner's budget (55 s). A check
        /// that waits on the throttle throws when the budget cancels (CheckExecutionService.ExecuteSingleCheckAsync's WaitAsync
        /// sits outside its try), so Task.WhenAll throws and the run's summary is lost. So the Quick Check run passes a cap
        /// below its budget. STRUCTURE: the named argument on the call, read with Roslyn.</summary>
        [Fact]
        public void The_quick_check_run_caps_each_command_below_its_budget()
        {
            Assert.True(QuickCheckRunner.CommandCapSeconds < QuickCheckRunner.GlobalBudget.TotalSeconds);
            Assert.True(QuickCheckRunner.CommandCapSeconds >= CheckTimeout.FloorSeconds);
            var path = Path.Combine(RawPassedScan.RepoRoot().FullName, "Data", "Services", "QuickCheckRunner.cs");
            var call = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetCompilationUnitRoot().DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "ExecuteChecksAsync" });
            Assert.Contains(call.ArgumentList.Arguments, a => a.NameColon?.Name.Identifier.Text == "commandTimeoutCapSeconds"
                && a.Expression.ToString() == nameof(QuickCheckRunner.CommandCapSeconds));
        }

        internal static List<Site> Enumerate()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var sites = new List<Site>();
            foreach (var rel in CheckPathFiles)
            {
                var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path), $"check-path file missing: {rel} (update CheckPathFiles)");
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
                foreach (var asg in tree.GetCompilationUnitRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    var leftName = asg.Left switch
                    {
                        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
                        IdentifierNameSyntax i => i.Identifier.Text,
                        MemberBindingExpressionSyntax b => b.Name.Identifier.Text,
                        _ => null,
                    };
                    if (leftName != "CommandTimeout") continue;
                    var line = asg.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    sites.Add(new Site(rel, line, EnclosingMember(asg), asg.Right.ToString().Trim(), IsResolverCall(asg.Right)));
                }
            }
            return sites;
        }

        [Fact]
        public void Every_check_path_CommandTimeout_reads_the_resolver_or_is_allow_listed()
        {
            var sites = Enumerate();
            var allowed = AllowList.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var s in sites) _out.WriteLine($"{s.File}:{s.Line} {s.Member} = {s.Right} resolver={s.ReadsResolver}");
            var offenders = sites.Where(s => !s.ReadsResolver && !allowed.Contains(s.Key)).ToList();
            Assert.True(offenders.Count == 0,
                "CommandTimeout sites on the check paths that neither read CheckTimeout.Resolve nor are allow-listed: "
                + string.Join("; ", offenders.Select(o => $"{o.File}:{o.Line} [{o.Key}]")));
        }

        [Fact]
        public void The_check_command_reads_the_resolver()
        {
            var sites = Enumerate();
            Assert.Contains(sites, s => s.File == "Data/CheckExecutionService.cs" && s.Member == "ExecuteSingleCheckAsync" && s.ReadsResolver);
        }

        [Fact]
        public void Every_allow_list_row_matches_a_site_and_carries_a_reason()
        {
            var keys = Enumerate().Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            var stale = AllowList.Where(a => !keys.Contains(a.Key)).Select(a => a.Key).ToList();
            Assert.True(stale.Count == 0, "allow-list rows with no site (remove them): " + string.Join("; ", stale));
            Assert.All(AllowList, a => Assert.False(string.IsNullOrWhiteSpace(a.Reason), a.Key));
            Assert.Equal(AllowList.Length, AllowList.Select(a => a.Key).Distinct(StringComparer.Ordinal).Count());
        }
    }

    /// <summary>D4: <see cref="CheckTimeout.Resolve"/> is max(30, the configured Default Timeout).</summary>
    public class CheckTimeoutResolverTests
    {
        private static IConfiguration Config(string? value)
        {
            var d = new Dictionary<string, string?>();
            if (value != null) d[CheckTimeout.ConfigKey] = value;
            return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
        }

        [Fact]
        public void A_configured_300_is_honoured() => Assert.Equal(300, CheckTimeout.Resolve(Config("300")));

        [Fact]
        public void A_configured_value_below_30_is_raised_to_30() => Assert.Equal(30, CheckTimeout.Resolve(Config("5")));

        [Fact]
        public void An_absent_key_reads_as_60() => Assert.Equal(60, CheckTimeout.Resolve(Config(null)));

        [Fact]
        public void The_key_is_the_visible_query_timeout_not_the_orchestrator_one()
        {
            Assert.Equal("QueryTimeoutSeconds", CheckTimeout.ConfigKey);
            var orchestratorOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orchestrator:DefaultTimeoutSeconds"] = "300",
            }).Build();
            Assert.Equal(60, CheckTimeout.Resolve(orchestratorOnly));
        }

        [Fact]
        public void A_minimum_above_the_setting_wins_and_a_setting_above_it_is_honoured()
        {
            Assert.Equal(60, CheckTimeout.Resolve(Config("30"), minimumSeconds: 60));
            Assert.Equal(300, CheckTimeout.Resolve(Config("300"), minimumSeconds: 60));
        }

        [Fact]
        public void A_cap_below_the_setting_wins()
        {
            Assert.Equal(45, CheckTimeout.Resolve(Config("300"), capSeconds: 45));
            Assert.Equal(45, CheckTimeout.Resolve(Config(null), capSeconds: 45));
            Assert.Equal(30, CheckTimeout.Resolve(Config("5"), capSeconds: 45));
        }

        [Fact]
        public void A_value_that_is_not_a_number_reads_as_absent() =>
            Assert.Equal(CheckTimeout.Resolve(Config(null)), CheckTimeout.Resolve(Config("abc")));

        [Fact]
        public void No_configuration_reads_as_absent() =>
            Assert.Equal(CheckTimeout.Resolve(Config(null)), CheckTimeout.Resolve(null));
    }
}
