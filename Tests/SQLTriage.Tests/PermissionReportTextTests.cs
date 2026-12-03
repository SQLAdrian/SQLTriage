/* In the name of God, the Merciful, the Compassionate */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Models;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    /// <summary>
    /// The Test Connection permission report (lane sweep2-class1-1, 2026-09-24, invariant I-4). Pure-text
    /// cases for <see cref="PermissionReportText"/>, and one LiveFact that runs the REAL
    /// <see cref="MonitoringPermissionProbe"/> and the REAL text on live instances as sysadmin and as two
    /// fixture logins (EXECUTE AS LOGIN, read-only). There is no bUnit in this repo, so the rendered
    /// Servers page is proved by hand, not here.
    /// </summary>
    public sealed class PermissionReportTextTests
    {
        private readonly ITestOutputHelper _out;
        public PermissionReportTextTests(ITestOutputHelper output) => _out = output;

        /// <summary>Every optional row defaults to HELD (critic C5b), so the single-line cases below read only the
        /// required list. OptionalMonitoringGrantsTests covers the optional rows not held.</summary>
        private static MonitoringPermissionProbeResult R(
            bool sysadmin = false, int engine = 3, int major = 16,
            int? vss = 1, int? vsps = 1, int? vsss = 1, int? vad = 1, int? vadef = 1,
            int visible = 5, int notEnterable = 0, int? alterTrace = 1, int? vael = 1) =>
            new(sysadmin, engine, major, vss, vsps, vsss, vad, vadef, visible, notEnterable,
                MonitoringLoginPermissions.Optional.SelectMany(g => g.Objects).ToDictionary(o => o.Column, o => (int?)1),
                AlterTrace: alterTrace, ViewAnyErrorLog: vael);

        private IReadOnlyList<string> Lines(MonitoringPermissionProbeResult r, Exception? e = null)
        {
            var lines = PermissionReportText.Lines("MSI\\NEW2022", r, e);
            foreach (var l in lines) _out.WriteLine(l);
            return lines;
        }

        [Fact]
        public void Sysadmin_reads_as_nothing_missing()
        {
            var line = Assert.Single(Lines(R(sysadmin: true, vss: 0, vad: 0, vadef: 0, notEnterable: 5, alterTrace: 0)));
            Assert.Contains("sysadmin", line);
            Assert.StartsWith("MSI\\NEW2022: ", line);
        }

        [Fact]
        public void All_granted_reads_as_nothing_missing()
        {
            var line = Assert.Single(Lines(R()));
            Assert.Contains("no monitoring permission SQLTriage checks is missing", line);
        }

        [Fact]
        public void View_any_database_missing_is_named_with_what_it_affects()
        {
            var line = Assert.Single(Lines(R(vad: 0)));
            Assert.Contains("lacks VIEW ANY DATABASE", line);
            Assert.Contains(MonitoringLoginPermissions.All.Single(p => p.Name == "VIEW ANY DATABASE").WithoutIt, line);
        }

        [Fact]
        public void View_server_state_missing_on_2019_is_named()
        {
            var line = Assert.Single(Lines(R(major: 15, vss: 0, vsps: null, vsss: null)));
            Assert.Contains("lacks VIEW SERVER STATE", line);
        }

        [Fact]
        public void View_server_state_missing_on_2022_without_performance_state_is_named()
        {
            Assert.Contains("lacks VIEW SERVER STATE", Assert.Single(Lines(R(vss: 0, vsps: 0, vsss: 0))));
        }

        /// <summary>Critic M5: VIEW SERVER PERFORMANCE STATE held is not reported as VIEW SERVER STATE missing.</summary>
        [Fact]
        public void Performance_state_only_on_2022_is_not_reported_missing_view_server_state_and_says_other_sessions_read_unknown()
        {
            // Lane gemini-tables-build batch 3 (critic B3-D9): (vss 0, vsps 1, vael 1) -> exactly one line, the Q1 line.
            var lines = Lines(R(vss: 0, vsps: 1, vsss: 0));
            var line = Assert.Single(lines);
            Assert.Equal("MSI\\NEW2022: " + PermissionReportText.PerformanceStateWithoutServerState, line);
            Assert.Contains("(Long-Running Query, Blocking Process and Blocked Session Count) will read Unknown", line);
            Assert.DoesNotContain(lines, l => l.Contains("lacks VIEW SERVER STATE", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.Contains("no monitoring permission SQLTriage checks is missing", StringComparison.Ordinal));
            Assert.DoesNotContain(PermissionReportText.Missing(R(vss: 0, vsps: 1, vsss: 0)), n => n == MonitoringLoginPermissions.ViewServerState);
        }

        /// <summary>Lane bundle-alerts-small M5: a login with VIEW SERVER PERFORMANCE STATE but neither VIEW SERVER STATE nor
        /// VIEW ANY ERROR LOG is told its three error-log alerts read Unknown (D-12: refused 27219 on 2022 and 2025). VIEW
        /// SERVER STATE is still not reported missing: Missing() is unchanged.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(null)]
        public void Performance_state_without_the_error_log_says_the_three_error_log_alerts_read_unknown(int? vael)
        {
            // Lane gemini-tables-build batch 3 (critic B3-D9): (vss 0, vsps 1, vael 0 or null) -> exactly two lines, the
            // error-log line then the Q1 line.
            var lines = Lines(R(vss: 0, vsps: 1, vsss: 0, vael: vael));
            Assert.Equal(2, lines.Count);
            Assert.Equal("MSI\\NEW2022: " + PermissionReportText.PerformanceStateWithoutErrorLog, lines[0]);
            Assert.Contains("Error Log Entry (Sev >= 17), Error Log Fatal Entry and Login Failure Detected) will read Unknown", lines[0]);
            Assert.Equal("MSI\\NEW2022: " + PermissionReportText.PerformanceStateWithoutServerState, lines[1]);
            Assert.DoesNotContain(lines, l => l.Contains("lacks VIEW SERVER STATE", StringComparison.Ordinal));
        }

        /// <summary>Lane gemini-tables-build batch 3 (critic B3-D3 Q1): the other-sessions line is absent whenever VIEW SERVER
        /// STATE is held, or when neither state permission is held (then VIEW SERVER STATE is reported missing instead).</summary>
        [Theory]
        [InlineData(1, 1, 1)]          // both held (SQL Server 2022)
        [InlineData(1, null, null)]    // SQL Server 2017/2019 with VIEW SERVER STATE
        [InlineData(0, 0, 1)]          // neither state permission: the missing-permission line instead
        [InlineData(0, null, null)]    // SQL Server 2017/2019 without VIEW SERVER STATE
        public void The_other_sessions_line_is_absent_unless_only_performance_state_is_held(int vss, int? vsps, int? vael)
        {
            var lines = Lines(R(vss: vss, vsps: vsps, vsss: vsps, vael: vael));
            Assert.DoesNotContain(lines, l => l.Contains(PermissionReportText.PerformanceStateWithoutServerState, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0, 1, 1)]   // VIEW ANY ERROR LOG held: SQL Server 2022 lets it read the error log
        [InlineData(1, 1, 0)]   // VIEW SERVER STATE held
        [InlineData(1, null, null)]   // SQL Server 2017/2019 with VIEW SERVER STATE
        [InlineData(0, 0, 0)]   // neither state permission: VIEW SERVER STATE is reported missing instead
        public void The_error_log_line_is_absent_when_the_error_log_is_readable_or_state_is_already_missing(int vss, int? vsps, int? vael)
        {
            var lines = Lines(R(vss: vss, vsps: vsps, vsss: vsps, vael: vael));
            Assert.DoesNotContain(lines, l => l.Contains(PermissionReportText.PerformanceStateWithoutErrorLog, StringComparison.Ordinal));
        }

        [Fact]
        public void The_view_server_state_entry_names_the_three_error_log_alerts_and_view_any_error_log()
        {
            var vss = MonitoringLoginPermissions.All.Single(p => p.Name == MonitoringLoginPermissions.ViewServerState).WithoutIt;
            Assert.EndsWith(" The three error-log alerts (Error Log Entry (Sev >= 17), Error Log Fatal Entry and Login Failure Detected) also read Unknown, because SQL Server will not let the login read the error log. On SQL Server 2022 and later, VIEW ANY ERROR LOG is enough for those three.", vss);
            Assert.Contains("HAS_PERMS_BY_NAME(NULL, NULL, N'VIEW ANY ERROR LOG') AS view_any_error_log", MonitoringPermissionProbe.Sql);
        }

        [Fact]
        public void A_null_reading_means_the_permission_does_not_exist_and_is_never_reported()
        {
            var line = Assert.Single(Lines(R(vss: null, vsps: null, vsss: null, vad: null, vadef: null, alterTrace: null)));
            Assert.Contains("no monitoring permission SQLTriage checks is missing", line);
        }

        /// <summary>Lane min-priv-login-adds-alter-trace (2026-10-15): ALTER TRACE missing is named with what it turns off
        /// (WithoutIt) AND what else the grant allows (AlsoAllows), in that order, on one line.</summary>
        [Fact]
        public void Alter_trace_missing_is_named_with_what_it_affects_and_what_else_it_allows()
        {
            var entry = MonitoringLoginPermissions.All.Single(p => p.Name == MonitoringLoginPermissions.AlterTrace);
            Assert.False(string.IsNullOrWhiteSpace(entry.AlsoAllows));
            var line = Assert.Single(Lines(R(alterTrace: 0)));
            Assert.Equal($"MSI\\NEW2022: the login lacks ALTER TRACE. {entry.WithoutIt} {entry.AlsoAllows}", line);
        }

        [Fact]
        public void Alter_trace_held_adds_no_line()
        {
            var lines = Lines(R(alterTrace: 1));
            Assert.DoesNotContain(lines, l => l.Contains("ALTER TRACE", StringComparison.Ordinal));
            Assert.Contains("no monitoring permission SQLTriage checks is missing", Assert.Single(lines));
        }

        /// <summary>Only an entry that sets AlsoAllows gets the extra sentence: VIEW ANY DATABASE's line ends at its WithoutIt.</summary>
        [Fact]
        public void An_entry_without_also_allows_gets_no_extra_sentence()
        {
            var entry = MonitoringLoginPermissions.All.Single(p => p.Name == MonitoringLoginPermissions.ViewAnyDatabase);
            Assert.Null(entry.AlsoAllows);
            Assert.EndsWith(entry.WithoutIt, Assert.Single(Lines(R(vad: 0))), StringComparison.Ordinal);
        }

        [Fact]
        public void Cannot_enter_some_databases_names_n_of_m()
        {
            var line = Assert.Single(Lines(R(visible: 7, notEnterable: 3)));
            Assert.Contains("cannot enter 3 of the 7 online user databases", line);
        }

        [Fact]
        public void Cannot_enter_any_database_says_any()
        {
            var line = Assert.Single(Lines(R(visible: 4, notEnterable: 4)));
            Assert.Contains("cannot enter any of the 4 online user databases", line);
            Assert.Contains("read Unknown", line);
        }

        [Fact]
        public void Several_missing_give_one_line_each_in_list_order()
        {
            var lines = Lines(R(vss: 0, vsps: 0, vadef: 0, visible: 4, notEnterable: 4));
            Assert.Equal(3, lines.Count);
            Assert.Contains("VIEW SERVER STATE", lines[0]);
            Assert.Contains("VIEW ANY DEFINITION", lines[1]);
            Assert.Contains("cannot enter any of the 4", lines[2]);
        }

        [Fact]
        public void A_failed_probe_says_the_permissions_could_not_be_checked()
        {
            var line = Assert.Single(PermissionReportText.Lines("MSI\\OLD2017", null, new InvalidOperationException("boom")));
            Assert.Contains("could not check the monitoring login's permissions", line);
            Assert.Contains("unchanged", line);
        }

        [Fact]
        public void Azure_sql_database_is_not_checked()
        {
            var line = Assert.Single(Lines(R(engine: 5, vss: 0, vad: 0, vadef: 0, notEnterable: 5)));
            Assert.Contains("not checked on Azure SQL Database", line);
        }

        // ── LIVE: the real probe and the real text ──────────────────────────────────────────────────────

        /// <summary>
        /// Armed by SQLTRIAGE_PERMISSION_PROBE_INSTANCES (semicolon-separated, e.g.
        /// <c>lpc:MSI\OLD2017;lpc:MSI\NEW2022</c>). Connects with Windows authentication as the login running
        /// the test (sysadmin on the build box), runs the REAL probe as that login and, on the SAME connection,
        /// under EXECUTE AS LOGIN for the fixture logins sqlt_plain (CONNECT SQL only) and sqlt_novad (DENY VIEW
        /// ANY DATABASE, GRANT VIEW SERVER STATE). Read-only: nothing is created or altered.
        /// <para>The optional grants (lane min-priv-optional-grants, fix round 1, verifier V-F1): the sysadmin result must
        /// read every <see cref="MonitoringPermissionProbeResult.OptionalObjectBits"/> value as 1, and sqlt_plain (no msdb
        /// grant) every value as 0 with exactly one "optional, not held" line per <see cref="MonitoringLoginPermissions.Optional"/>
        /// row. This is the only test that covers the step from the reader's columns to OptionalObjectBits in
        /// <see cref="MonitoringPermissionProbe.ProbeAsync"/>, so it goes RED only when ARMED (mutation V10 forces every bit to 1).</para>
        /// </summary>
        [LiveFact("SQLTRIAGE_PERMISSION_PROBE_INSTANCES")]
        public async Task The_real_probe_reads_the_expected_gaps_on_live_instances()
        {
            var armed = Environment.GetEnvironmentVariable("SQLTRIAGE_PERMISSION_PROBE_INSTANCES");
            Assert.False(string.IsNullOrWhiteSpace(armed), "the attribute skips an unarmed run; this makes a weakened attribute fail");
            foreach (var target in armed!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var connection = new ServerConnection
                {
                    Id = Guid.NewGuid().ToString(), ServerNames = target, UseWindowsAuthentication = true,
                    TrustServerCertificate = true, ConnectionTimeout = 10, IsEnabled = true,
                };
                await using var sql = new SqlConnection(connection.GetConnectionString(target, "master"));
                await sql.OpenAsync();

                var admin = await MonitoringPermissionProbe.ProbeAsync(sql);
                var adminLines = PermissionReportText.Lines(target, admin);
                foreach (var l in adminLines) _out.WriteLine("sysadmin   " + l);
                Assert.True(admin.IsSysadmin, $"{target}: the test login is not sysadmin, so the sysadmin case is not measured");
                Assert.Contains("sysadmin", Assert.Single(adminLines));
                Assert.True(admin.OnlineUserDatabasesVisible > 0, $"{target}: no online user database, so the enter check is not measured");
                AssertEveryOptionalBit(target, "sysadmin", admin, 1);

                var plain = await ProbeAs(sql, "sqlt_plain");
                var plainLines = PermissionReportText.Lines(target, plain);
                foreach (var l in plainLines) _out.WriteLine("sqlt_plain " + l);
                var plainMissing = PermissionReportText.Missing(plain);
                Assert.Contains("VIEW SERVER STATE", plainMissing);
                Assert.Contains("VIEW ANY DEFINITION", plainMissing);
                Assert.Contains("ALTER TRACE", plainMissing);   // lane min-priv-login-adds-alter-trace: sqlt_plain holds CONNECT SQL only
                Assert.DoesNotContain("VIEW ANY DATABASE", plainMissing);
                Assert.Contains(plainLines, l => l.Contains($"cannot enter any of the {admin.OnlineUserDatabasesVisible} online user database", StringComparison.Ordinal));
                AssertEveryOptionalBit(target, "sqlt_plain", plain, 0);
                var plainOptional = plainLines.Where(l => l.Contains("optional, not held", StringComparison.Ordinal)).ToList();
                Assert.Equal(MonitoringLoginPermissions.Optional.Count, plainOptional.Count);
                foreach (var g in MonitoringLoginPermissions.Optional)
                    Assert.Single(plainOptional, l => l.StartsWith($"{target}: optional, not held: {g.Name}.", StringComparison.Ordinal));
                _out.WriteLine($"ASSERT {target} sqlt_plain: {plainOptional.Count} \"optional, not held\" line(s), one per Optional row ({MonitoringLoginPermissions.Optional.Count}): ok");

                var novad = await ProbeAs(sql, "sqlt_novad");
                var novadLines = PermissionReportText.Lines(target, novad);
                foreach (var l in novadLines) _out.WriteLine("sqlt_novad " + l);
                Assert.Contains("VIEW ANY DATABASE", PermissionReportText.Missing(novad));
                Assert.DoesNotContain("VIEW SERVER STATE", PermissionReportText.Missing(novad));
            }
        }

        /// <summary>Every object column on every optional row was read, and reads exactly <paramref name="expected"/>.</summary>
        private void AssertEveryOptionalBit(string target, string who, MonitoringPermissionProbeResult r, int expected)
        {
            Assert.NotNull(r.OptionalObjectBits);
            var columns = MonitoringLoginPermissions.Optional.SelectMany(g => g.Objects).Select(o => o.Column).ToList();
            _out.WriteLine($"{who,-10} optional bits: " + string.Join(", ", columns.Select(c =>
                $"{c}={(r.OptionalObjectBits!.TryGetValue(c, out var b) ? (b?.ToString() ?? "NULL") : "absent")}")));
            foreach (var c in columns)
            {
                Assert.True(r.OptionalObjectBits!.TryGetValue(c, out var bit), $"{target} {who}: the probe result has no {c}");
                Assert.True(bit == expected, $"{target} {who}: {c} read {(bit?.ToString() ?? "NULL")}, expected {expected}");
            }
            _out.WriteLine($"ASSERT {target} {who}: all {columns.Count} optional bits == {expected}: ok");
        }

        private static async Task<MonitoringPermissionProbeResult> ProbeAs(SqlConnection sql, string login)
        {
            await using (var impersonate = new SqlCommand($"EXECUTE AS LOGIN = N'{login}';", sql))
                await impersonate.ExecuteNonQueryAsync();
            try
            {
                return await MonitoringPermissionProbe.ProbeAsync(sql);
            }
            finally
            {
                await using var revert = new SqlCommand("REVERT;", sql);
                await revert.ExecuteNonQueryAsync();
            }
        }
    }
}
