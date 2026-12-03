/* In the name of God, the Merciful, the Compassionate */

// ── The topology client count is never a count of the login's own session (lane gemini-tables-build batch 3) ──
//
// INVARIANT (critic B3-D4, B3-D13, item dmv-read-without-vss-silently-reads-own-session): every C#-side reader of a view
// SQL Server FILTERS for a login without VIEW SERVER STATE that shows a count either checks the permission in the same
// batch and reports the count as not measured, or is listed with why it is own-session by design. This class holds the
// topology probe's client count to it: SqlTopologyProbe.ClientCountSql reads the VIEW SERVER STATE bit beside the count,
// ApplyClientCount leaves the count null when the bit is not 1, ApplyProbeOutcome names it in Unmeasured with the ruled
// sentence, DiscoveredServerTriage shows that sentence as the Reason, and /environment sums only measured counts.
// The live arm is DmvServerStateLiveTests below (armed, never in a lane-check class list).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using SQLTriage.Data.Services.Discovery;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class TopologyClientCountTests
    {
        private const string RuledUnmeasured = "Connected, but the client count needs VIEW SERVER STATE, so it was not measured.";
        private const string RuledTooltip = "Clients: not measured (the login lacks VIEW SERVER STATE)";

        private static ProbeResult Read(object? count, object? vss)
        {
            var r = new ProbeResult { Server = "s" };
            SqlTopologyProbe.ApplyClientCount(r, count, vss);
            SqlTopologyProbe.ApplyProbeOutcome(r, connectionWasOpen: true, failure: null, step: SqlTopologyProbe.ReadClientCount);
            return r;
        }

        [Fact]
        public void The_unmeasured_sentence_is_the_ruled_one()
        {
            Assert.Equal(RuledUnmeasured, SqlTopologyProbe.ClientCountNeedsViewServerStateText);
        }

        [Fact]
        public void A_count_read_with_view_server_state_is_a_measurement()
        {
            var r = Read(7, 1);
            Assert.True(r.Reachable);
            Assert.Equal(7, r.ClientCount);
            Assert.False(r.ClientCountNeedsViewServerState);
            Assert.Null(r.Unmeasured);
            Assert.Null(r.Error);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void A_count_read_without_view_server_state_is_null_and_named(int? vss)
        {
            // The login's own session is all SQL Server shows it: the count read 1, which is not the server's client count.
            var r = Read(1, vss);
            Assert.True(r.Reachable);
            Assert.Null(r.ClientCount);
            Assert.True(r.ClientCountNeedsViewServerState);
            Assert.Equal(RuledUnmeasured, r.Unmeasured);
            Assert.Null(r.Error);
        }

        [Fact]
        public void A_refused_read_keeps_its_refusal_sentence_and_no_count()
        {
            var r = new ProbeResult { Server = "s" };
            var refused = ServerAnswerClassifierTests.MakeSqlException((229, (byte)14));
            SqlTopologyProbe.ApplyProbeOutcome(r, connectionWasOpen: true, failure: refused, step: SqlTopologyProbe.ReadClientCount);
            Assert.True(r.Reachable);
            Assert.Null(r.ClientCount);
            Assert.StartsWith($"Connected, but {SqlTopologyProbe.ReadClientCount} did not finish: ", r.Unmeasured);
        }

        [Fact]
        public void Triage_shows_the_unmeasured_sentence_as_the_reason()
        {
            var node = new TopologyNode { Server = "s", Reachable = true, Unmeasured = Read(1, 0).Unmeasured, ClientCountNeedsViewServerState = true };
            var c = Assert.Single(DiscoveredServerTriage.Classify(new[] { "s" },
                new Dictionary<string, TopologyNode> { ["s"] = node }, Array.Empty<string>(), null));
            Assert.Equal(AlertEvaluationService.ServerReachability.Reached, c.Reachability);
            Assert.Equal(RuledUnmeasured, c.Reason);
        }

        private sealed class CallFinder : TSqlFragmentVisitor
        {
            public readonly List<string> HasPermsLiterals = new();
            public bool ReadsEngineEdition;
            public override void ExplicitVisit(FunctionCall node)
            {
                var name = node.FunctionName?.Value ?? "";
                var literals = node.Parameters.OfType<StringLiteral>().Select(p => p.Value).ToList();
                if (string.Equals(name, "HAS_PERMS_BY_NAME", StringComparison.OrdinalIgnoreCase)) HasPermsLiterals.AddRange(literals);
                if (string.Equals(name, "SERVERPROPERTY", StringComparison.OrdinalIgnoreCase) && literals.Contains("EngineEdition")) ReadsEngineEdition = true;
                base.ExplicitVisit(node);
            }
        }

        /// <summary>STRUCTURE: the client count SQL's syntax tree reads the count and the VIEW SERVER STATE bit in ONE batch, and
        /// the bit is read beside the count, never instead of it (a login refused the DMV outright still takes the refusal path).</summary>
        [Fact]
        public void The_client_count_sql_returns_the_view_server_state_bit_beside_the_count()
        {
            var script = AlertQueryCensusSource.Parse(SqlTopologyProbe.ClientCountSql, out var errors);
            Assert.True(script != null && errors.Count == 0, "ClientCountSql does not parse: " + AlertQueryCensusSource.DescribeParseErrors(errors));
            var statements = script!.Batches.SelectMany(b => b.Statements).ToList();

            var select = Assert.Single(statements.OfType<SelectStatement>());
            var spec = Assert.IsType<QuerySpecification>(select.QueryExpression);
            Assert.Equal(2, spec.SelectElements.Count);
            var from = Assert.IsType<NamedTableReference>(Assert.Single(spec.FromClause.TableReferences));
            Assert.Equal("sys.dm_exec_sessions", from.SchemaObject.SchemaIdentifier.Value + "." + from.SchemaObject.BaseIdentifier.Value);
            var second = Assert.IsType<SelectScalarExpression>(spec.SelectElements[1]);
            var bit = Assert.IsType<VariableReference>(second.Expression);
            Assert.Equal("vss", bit.Name.TrimStart('@'), ignoreCase: true);

            var declare = Assert.Single(statements.OfType<DeclareVariableStatement>());
            var finder = new CallFinder();
            declare.Accept(finder);
            Assert.Contains("VIEW SERVER STATE", finder.HasPermsLiterals);
            Assert.True(finder.ReadsEngineEdition, "the bit must count as held on Azure SQL Database (EngineEdition 5), as guard G4 does");
        }

        [Fact]
        public void The_hosts_sum_names_how_many_counts_were_not_measured()
        {
            Assert.Equal(" (2 not measured)", SqlTopologyProbe.NotMeasuredSuffix(new int?[] { 3, null, 0, null }));
            Assert.Equal(" (1 not measured)", SqlTopologyProbe.NotMeasuredSuffix(new int?[] { null }));
            Assert.Equal("", SqlTopologyProbe.NotMeasuredSuffix(new int?[] { 3, 0 }));
            Assert.Equal("", SqlTopologyProbe.NotMeasuredSuffix(Array.Empty<int?>()));
        }

        /// <summary>⚠ A TRIPWIRE, NOT THE GUARANTEE: it reads the CHARACTERS of the page and the script (no JavaScript is run
        /// here). It keeps the ruled badge and tooltip (critic B3-D4) and the page's flag from being dropped unnoticed.</summary>
        [Fact]
        public void The_environment_page_and_script_render_an_unmeasured_count_as_not_measured_TRIPWIRE()
        {
            var root = RawPassedScan.RepoRoot().FullName;
            var js = File.ReadAllText(Path.Combine(root, "wwwroot", "scripts", "environmentView.js"));
            Assert.Contains("(nd.counts.hosts == null ? '?' : nd.counts.hosts)+'h", js);
            Assert.Contains("if (hit.hostsNotMeasured) html += '<br>" + RuledTooltip + "';", js);
            Assert.Contains("hostsNotMeasured: !!s.hostsNotMeasured", js);
            var page = File.ReadAllText(Path.Combine(root, "Pages", "EnvironmentView.razor"));
            Assert.Contains("hostsNotMeasured = meta?.ClientCountNeedsViewServerState ?? false,", page);
            Assert.Contains("@($\"{_serverResults.Sum(s => s.HostCount ?? 0)} hosts{SqlTopologyProbe.NotMeasuredSuffix(_serverResults.Select(s => s.HostCount))}\")", page);
            Assert.Contains("ser.HostCount = n.ClientCount;", page);
        }
    }

    /// <summary>
    /// The live arm (critic item 2 live probe, steps 2 and 4), on the local test instances. Armed by DMV_VSS_LIVE_INSTANCES
    /// (semicolon list); the topology tests also need DMV_VSS_LIVE_PLAIN_USER / _PWD (a SQL login without VIEW SERVER STATE)
    /// or DMV_VSS_LIVE_VSS_USER / _PWD (a SQL login holding it), which the packet step creates for the run and drops after.
    /// The Test Connection test impersonates the fixture login sqlt_plain on a Windows connection (EXECUTE AS LOGIN).
    /// Unarmed, every test skips; never list this class in a lane-check.
    /// </summary>
    public sealed class DmvServerStateLiveTests
    {
        private const string InstancesVar = "DMV_VSS_LIVE_INSTANCES";
        private const string PlainUserVar = "DMV_VSS_LIVE_PLAIN_USER", PlainPwdVar = "DMV_VSS_LIVE_PLAIN_PWD";
        private const string VssUserVar = "DMV_VSS_LIVE_VSS_USER", VssPwdVar = "DMV_VSS_LIVE_VSS_PWD";
        private readonly ITestOutputHelper _out;
        public DmvServerStateLiveTests(ITestOutputHelper output) => _out = output;

        private static string Env(string v) => LiveFactAttribute.RequireArmed(v);
        private static string[] Instances() => Env(InstancesVar).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static ServerConnection Login(string server, string userVar, string pwdVar)
        {
            var c = new ServerConnection
            {
                ServerNames = server,
                UseWindowsAuthentication = false,
                AuthenticationType = SQLTriage.Data.Models.AuthenticationTypes.SqlServer,
                Username = Env(userVar),
                TrustServerCertificate = true,
                IsEnabled = true,
                ConnectionTimeout = 5,
            };
            c.SetPassword(Env(pwdVar));
            return c;
        }

        [LiveFact(InstancesVar, PlainUserVar, PlainPwdVar)]
        public async Task Topology_a_login_without_view_server_state_reads_no_client_count_and_says_why()
        {
            foreach (var server in Instances())
            {
                var r = await new SqlTopologyProbe().ProbeAsync(Login(server, PlainUserVar, PlainPwdVar), server, 15, CancellationToken.None);
                _out.WriteLine($"PLAIN {server}: reachable={r.Reachable} error={r.Error ?? "none"} clients={(r.ClientCount?.ToString() ?? "null")} needsVss={r.ClientCountNeedsViewServerState} unmeasured={r.Unmeasured ?? "none"}");
                Assert.True(r.Reachable, server + ": " + r.Error);
                Assert.Null(r.ClientCount);
                Assert.True(r.ClientCountNeedsViewServerState);
                Assert.Equal(SqlTopologyProbe.ClientCountNeedsViewServerStateText, r.Unmeasured);
            }
        }

        [LiveFact(InstancesVar, VssUserVar, VssPwdVar)]
        public async Task Topology_a_login_with_view_server_state_reads_a_client_count()
        {
            foreach (var server in Instances())
            {
                var r = await new SqlTopologyProbe().ProbeAsync(Login(server, VssUserVar, VssPwdVar), server, 15, CancellationToken.None);
                _out.WriteLine($"VSS {server}: reachable={r.Reachable} error={r.Error ?? "none"} clients={(r.ClientCount?.ToString() ?? "null")} needsVss={r.ClientCountNeedsViewServerState} unmeasured={r.Unmeasured ?? "none"}");
                Assert.True(r.Reachable, server + ": " + r.Error);
                Assert.NotNull(r.ClientCount);
                Assert.False(r.ClientCountNeedsViewServerState);
                Assert.Null(r.Unmeasured);
            }
        }

        [LiveFact(InstancesVar)]
        public async Task Test_connection_for_sqlt_plain_names_view_server_state_missing_and_no_other_sessions_line()
        {
            foreach (var server in Instances())
            {
                var cs = new SqlConnectionStringBuilder
                {
                    DataSource = server, InitialCatalog = "master", IntegratedSecurity = true,
                    TrustServerCertificate = true, Pooling = false, ConnectTimeout = 15,
                }.ConnectionString;
                await using var conn = new SqlConnection(cs);
                await conn.OpenAsync();
                using (var impersonate = new SqlCommand("EXECUTE AS LOGIN = N'sqlt_plain';", conn))
                    await impersonate.ExecuteNonQueryAsync();
                MonitoringPermissionProbeResult probe;
                try { probe = await MonitoringPermissionProbe.ProbeAsync(conn); }
                finally
                {
                    using var revert = new SqlCommand("REVERT;", conn);
                    await revert.ExecuteNonQueryAsync();
                }
                var lines = PermissionReportText.Lines(server, probe);
                foreach (var l in lines) _out.WriteLine("LINE " + l);
                Assert.Equal(0, probe.ViewServerState);
                Assert.Contains(lines, l => l.Contains("the login lacks VIEW SERVER STATE", StringComparison.Ordinal));
                Assert.DoesNotContain(lines, l => l.Contains(PermissionReportText.PerformanceStateWithoutServerState, StringComparison.Ordinal));
            }
        }
    }
}
