/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// INVARIANT I-3 (lane sweep2-class1-1, 2026-09-24): there is ONE list of the permissions the monitoring
    /// login needs, <see cref="MonitoringLoginPermissions.All"/>. These tests hold the list to the code: every
    /// sentence's cites (kept test-side in <see cref="MonitoringLoginPermissionCites"/>) exist, the probe reads every server-level entry (read from the probe SQL's parse
    /// tree), and the report handles every server-level entry.
    /// </summary>
    public sealed class MonitoringLoginPermissionsTests
    {
        private readonly ITestOutputHelper _out;
        public MonitoringLoginPermissionsTests(ITestOutputHelper output) => _out = output;

        private static string RepoRoot() => RawPassedScan.RepoRoot().FullName;

        /// <summary>
        /// ⚠ A TRIPWIRE, NOT THE GUARANTEE: this reads CHARACTERS. It checks that each cited file exists and
        /// still contains the cited string, so a sentence cannot silently outlive the code it describes. It
        /// cannot tell whether the code still DOES what the sentence says; the censuses named in the cites
        /// (AlertDatabaseVisibilityGuardCensusTests) and the live proofs carry that.
        /// </summary>
        [Fact]
        public void Every_cite_names_a_file_and_a_string_that_exist()
        {
            var failures = new List<string>();
            var checkedCites = 0;
            foreach (var p in MonitoringLoginPermissions.All)
            {
                Assert.True(MonitoringLoginPermissionCites.ByPermission.TryGetValue(p.Name, out var cites),
                    $"{p.Name} has no entry in MonitoringLoginPermissionCites.ByPermission");
                Assert.NotEmpty(cites!);
                foreach (var c in cites!)
                {
                    checkedCites++;
                    var path = Path.Combine(RepoRoot(), c.File.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(path)) { failures.Add($"{p.Name}: cites {c.File}, which does not exist"); continue; }
                    if (!File.ReadAllText(path).Contains(c.Contains, StringComparison.Ordinal))
                        failures.Add($"{p.Name}: cites {c.File} for \"{c.Contains}\", which is no longer in that file");
                }
            }
            _out.WriteLine($"cites checked: {checkedCites}");
            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures)
                + Environment.NewLine + "CHECK: whether the sentence (WithoutIt) is still true of the code, then fix the cite or the sentence.");
        }

        /// <summary>
        /// L-INV-2 (lane community-leak-accesssurface-cite, 2026-09-29): the cites moved out of product code into
        /// <see cref="MonitoringLoginPermissionCites"/>, so nothing ties a permission to its cites by construction any
        /// more. This holds the tie: the table's keys are EXACTLY All's names (no permission without cites, no cite
        /// for a permission that does not exist), and every permission keeps at least one cite.
        /// </summary>
        [Fact]
        public void The_cite_table_covers_exactly_the_list()
        {
            var names = MonitoringLoginPermissions.All.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var keys = MonitoringLoginPermissionCites.ByPermission.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.Equal(names, keys);
            foreach (var (name, cites) in MonitoringLoginPermissionCites.ByPermission)
            {
                Assert.True(cites.Count > 0, $"{name} has no cite");
                Assert.All(cites, c => Assert.False(string.IsNullOrWhiteSpace(c.File) || string.IsNullOrWhiteSpace(c.Contains), $"{name}: an empty cite"));
            }
            // All 14 cites moved (4 / 2 / 6 / 2). A count pinned here would measure the table, not the code, so it is
            // printed for the record rather than asserted.
            _out.WriteLine("cites per permission: " + string.Join(", ", MonitoringLoginPermissionCites.ByPermission.Select(kv => $"{kv.Key}={kv.Value.Count}")));
        }

        /// <summary>The server-level entries are exactly what the probe reads with HAS_PERMS_BY_NAME, besides the
        /// two SQL Server 2022 finer halves of VIEW SERVER STATE. Enumerated from the probe SQL's syntax tree.</summary>
        [Fact]
        public void The_probe_reads_every_server_level_permission_on_the_list()
        {
            var script = new TSql160Parser(true).Parse(new StringReader(MonitoringPermissionProbe.Sql), out var errors) as TSqlScript;
            Assert.True(script != null && errors.Count == 0, "the probe SQL does not parse: " + string.Join("; ", errors.Select(e => e.Message)));
            var probed = new List<string>();
            script!.Accept(new HasPermsVisitor(probed));
            _out.WriteLine("HAS_PERMS_BY_NAME in the probe: " + string.Join(", ", probed));

            var serverLevel = MonitoringLoginPermissions.All.Where(p => p.Scope == MonitoringPermissionScope.Server).Select(p => p.Name).ToList();
            Assert.NotEmpty(serverLevel);
            foreach (var name in serverLevel)
                Assert.Contains(name, probed);
            Assert.Equal(
                new[] { "VIEW ANY ERROR LOG", "VIEW SERVER PERFORMANCE STATE", "VIEW SERVER SECURITY STATE" },
                probed.Except(serverLevel).OrderBy(x => x, StringComparer.Ordinal));
        }

        /// <summary>SERVER-scope HAS_PERMS_BY_NAME calls only: the first argument is a NULL literal (critic C5a, lane
        /// min-priv-optional-grants). The msdb OBJECT calls for the optional grants are held to their own list by
        /// OptionalMonitoringGrantsTests.The_probe_reads_every_optional_object_and_nothing_else.</summary>
        private sealed class HasPermsVisitor : TSqlFragmentVisitor
        {
            private readonly List<string> _names;
            public HasPermsVisitor(List<string> names) => _names = names;
            public override void ExplicitVisit(FunctionCall node)
            {
                if (string.Equals(node.FunctionName?.Value, "HAS_PERMS_BY_NAME", StringComparison.OrdinalIgnoreCase)
                    && node.Parameters.Count >= 3 && node.Parameters[0] is NullLiteral && node.Parameters[2] is StringLiteral lit)
                    _names.Add(lit.Value);
                base.ExplicitVisit(node);
            }
        }

        /// <summary>The report's Missing() has an arm for every server-level entry: an all-zero reading names them all.</summary>
        [Fact]
        public void The_report_handles_every_server_level_entry()
        {
            var none = new MonitoringPermissionProbeResult(false, 3, 16, 0, 0, 0, 0, 0, 0, 0, AlterTrace: 0);
            Assert.Equal(
                MonitoringLoginPermissions.All.Where(p => p.Scope == MonitoringPermissionScope.Server).Select(p => p.Name),
                PermissionReportText.Missing(none));
        }

        [Fact]
        public void The_list_is_well_formed()
        {
            var all = MonitoringLoginPermissions.All;
            Assert.NotEmpty(all);
            Assert.Equal(all.Count, all.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains(all, p => p.Scope == MonitoringPermissionScope.PerDatabase);
            foreach (var p in all)
            {
                Assert.False(string.IsNullOrWhiteSpace(p.WithoutIt), p.Name);
                Assert.DoesNotContain("—", p.WithoutIt);   // voice guide: no em-dashes in new copy
                Assert.EndsWith(".", p.WithoutIt);
            }
        }

        /// <summary>Critic L3 and H7: CONNECT SQL is always held on an open connection, and db_backupoperator
        /// does not give the backup-history read. Neither may be listed.</summary>
        [Theory]
        [InlineData("CONNECT SQL")]
        [InlineData("db_backupoperator")]
        [InlineData("VIEW DATABASE STATE")]
        public void Is_not_on_the_list(string name) =>
            Assert.DoesNotContain(MonitoringLoginPermissions.All, p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
    }
}
