/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// LIVE (lane sp-triage-lowpriv-output, 2026-11-06). Invariant: a run of sp_triage by ANY login that is not sysadmin sends
// the client no error and returns its report. Every read such a login can be denied is either guarded before it runs (the
// registry reads, behind @CanReadRegistry; SpTriageRegistryReadGuardCensusTests pins that in the syntax tree) or sits in a
// TRY whose CATCH writes a skip row. And no value a skipped read left empty becomes a finding (shape rows R2a/R2b in the
// lane brief): no 'Power Plan' row for a login that did not read the plan, and the section 4 CPU row keeps its Summary when
// the CPU speed was not read. Fix round 1 widens that to every finding over a skipped read (the script's invariant beside
// @CanReadPasswordHash): ONE sysadmin run on the same instance is the reference, and a low-privilege run may carry an
// 'Empty Password' row, a 'Locked Pages in Memory' 'Consider...' row or an 'Instant File Initialization is OFF' row only
// when the sysadmin run carries the same row; and no 'Total PROC I/O per day: <n>GB/day' row stands beside a 'Proc-level
// I/O' Could not run row. Fix round 2 (brief section 11, G2-2) adds two: no cache-age bar row (section 2, Summary
// 'Uptime:...') and no section 99 'Oldest Cache: <n>' row beside a 'Query stats capture' Could not run row (F3d), and no
// 'Interesting TempDB file count' row with an empty Summary (F4). No static census can claim this (a denied extended procedure is not a parse property), so this
// class RUNS the shipped script as each low-privilege login and reads what the client got. It fails on any SqlException
// while the result sets are read, with FireInfoMessageEventOnUserErrors OFF, the setting the app runs sp_triage with
// (Data/DiagnosticScriptRunner.cs), so any server error of class 11 or more throws here exactly as it would in the app.
// On a failure it prints every SqlError as number|class|line|procedure|message.
//
// INVOCATION. Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to OLD2017 or NEW2022 reached with Windows authentication as
// a sysadmin (e.g. lpc:.\NEW2022). For each rig login in RigLogins that exists and is not sysadmin (the rest are logged and
// skipped; the test FAILS if none is left), it opens its own unpooled connection, creates the script's procedure as a
// TEMPORARY procedure (SpTriageUndeclaredVariableLiveCensusTests.TempProcedureBatch, #sp_triage_census) as the connecting
// login, then runs EXECUTE AS LOGIN = N'<login>'; EXEC ... @Export = 'SCREEN'; REVERT; in one batch. No login is created or
// changed. The TABLE run (one, as sqlt_plain) exports to a tempdb table named with a run token; whether that table was
// created is logged, not asserted (guest is not expected to create tables in tempdb), and it is dropped as the connecting
// login afterwards. Known gap: a path the instance does not reach (SQL below 2012, Azure, a domain-joined server) is not run.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SpTriageLowPrivilegeRunLiveTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
        private const string TempName = "#sp_triage_census";   // the name TempProcedureBatch() gives the procedure
        private const string ScreenArgs = "@Export = 'SCREEN', @PerfCounterSampleSeconds = 0, @TopIORankDBs = 0";
        private const string PowerPlanSkip = "could not run: Power plan, skipped: reading the Windows registry needs sysadmin";
        private const string ProcIoSkipPrefix = "could not run: Proc-level I/O";
        // The comma keeps out the separate 'Query stats capture index' step: the row reads 'could not run: <step>, ...'.
        private const string QueryStatsSkipPrefix = "could not run: Query stats capture, ";

        /// <summary>The rig's low-privilege logins, the set build window 141 ran as: VSS 0 / VAD 1, VSS 1 / VAD deny, the
        /// built-in policy login (VSS + VIEW ANY DEFINITION), VAD 0, and the two blind variants.</summary>
        private static readonly string[] RigLogins =
            { "sqlt_plain", "sqlt_novad", "##MS_PolicyTsqlExecutionLogin##", "sqlt_viewdef", "sqlt_vadblind", "sqlt_vssblind" };

        /// <summary>Logins WITH VIEW SERVER STATE: they reach the Power Plan row and the CPU history row, so the R2 rows are
        /// observable only for them (lane brief, critic ruling C1).</summary>
        private static readonly string[] R2Logins = { "sqlt_novad", "##MS_PolicyTsqlExecutionLogin##" };

        private readonly ITestOutputHelper _out;
        public SpTriageLowPrivilegeRunLiveTests(ITestOutputHelper output) => _out = output;

        private sealed record Row(string? SectionId, string? Section, string? Summary);
        private sealed record RunResult(List<Row> Rows, int ResultSets, SqlException? Error);

        private static string ConnectionString(string instance) => new SqlConnectionStringBuilder
        {
            DataSource = instance,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Pooling = false,
            ConnectTimeout = 10,
            ApplicationName = "SQLTriage-live-test",
        }.ConnectionString;

        private static async Task<(bool Exists, bool Sysadmin)> LoginStateAsync(string cs, string login)
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT COUNT(*), ISNULL(MAX(CONVERT(INT, IS_SRVROLEMEMBER(N'sysadmin', name))), 0) FROM sys.server_principals WHERE name = @n;", cn);
            cmd.Parameters.AddWithValue("@n", login);
            await using var rd = await cmd.ExecuteReaderAsync();
            await rd.ReadAsync();
            return (rd.GetInt32(0) > 0, rd.GetInt32(1) == 1);
        }

        /// <summary>One run as <paramref name="login"/> on a fresh connection; every result set is read. FireInfoMessage OFF.
        /// A null login runs as the connecting (sysadmin) login, with no EXECUTE AS: the reference run.</summary>
        private static async Task<RunResult> RunAsAsync(string cs, string? login, string execArgs)
        {
            var rows = new List<Row>();
            var sets = 0;
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using (var create = new SqlCommand(SpTriageUndeclaredVariableLiveCensusTests.TempProcedureBatch(), cn) { CommandTimeout = 120 })
                await create.ExecuteNonQueryAsync();   // a compile error here throws: the script does not install

            cn.FireInfoMessageEventOnUserErrors = false;   // the app's setting: an error of class 11 or more throws
            var text = login is null
                ? $"EXEC {TempName} {execArgs};"
                : $"EXECUTE AS LOGIN = N'{login.Replace("'", "''")}'; EXEC {TempName} {execArgs}; REVERT;";
            await using var run = new SqlCommand(text, cn) { CommandTimeout = 1800 };
            try
            {
                await using var rd = await run.ExecuteReaderAsync();
                do
                {
                    sets++;
                    var names = Enumerable.Range(0, rd.FieldCount).Select(rd.GetName).ToList();
                    int Col(string n) => names.FindIndex(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase));
                    var (sid, section, summary) = (Col("SectionID"), Col("Section"), Col("Summary"));
                    string? Get(int i) => i < 0 || rd.IsDBNull(i) ? null : rd.GetValue(i)?.ToString();
                    while (await rd.ReadAsync())
                        rows.Add(new Row(Get(sid), Get(section), Get(summary)));
                } while (await rd.NextResultAsync());
            }
            catch (SqlException ex)
            {
                return new RunResult(rows, sets, ex);
            }
            return new RunResult(rows, sets, null);
        }

        private void Report(string login, RunResult r)
        {
            _out.WriteLine($"{login}: {r.ResultSets} result sets, {r.Rows.Count} rows, exception: {(r.Error is null ? "none" : r.Error.Number + " " + r.Error.Message)}");
            foreach (var c in r.Rows.Where(x => x.Section == "Could not run")) _out.WriteLine($"  COULD NOT RUN ({login}): {c.Summary}");
            if (r.Error is not null)
                foreach (SqlError e in r.Error.Errors)
                    _out.WriteLine($"  ERROR ({login}): {e.Number}|{e.Class}|{e.LineNumber}|{e.Procedure}|{e.Message}");
        }

        /// <summary>R2a/R2b for a login that has VIEW SERVER STATE but is not sysadmin (critic ruling C1).</summary>
        private static IEnumerable<string> R2Offences(string login, List<Row> rows)
        {
            foreach (var p in rows.Where(x => x.Section == "Power Plan"))
                yield return $"{login}: a 'Power Plan' row ('{p.Summary}') was written though the plan was not read (R2b)";
            if (!rows.Any(x => x.Section == "Could not run" && x.Summary == PowerPlanSkip))
                yield return $"{login}: no Could not run row '{PowerPlanSkip}' (R2b)";
            var cpu = rows.Where(x => x.SectionId == "4" && x.Section is not null && x.Section.StartsWith("[", StringComparison.Ordinal)).ToList();
            if (cpu.Count == 0)
                yield return $"{login}: no section 4 CPU history row (the login has VIEW SERVER STATE, so the row is expected)";
            foreach (var c in cpu.Where(x => x.Summary is null))
                yield return $"{login}: the section 4 CPU row's Summary is NULL: the skipped CPU speed blanked it (R2a)";
        }

        /// <summary>Fix round 1 (lane brief section 9, rows F1b, F2b, F3b): a finding a low-privilege run may carry only when the
        /// sysadmin run on the same instance carries it too, because the login could not read what it judges.</summary>
        private static IEnumerable<string> SkippedReadOffences(string login, List<Row> rows, List<Row> sa)
        {
            static bool IsLpimConsider(Row x) => x.Section == "Locked Pages in Memory" && (x.Summary ?? "").StartsWith("Consider", StringComparison.Ordinal);
            foreach (var p in rows.Where(x => x.Section == "Empty Password"))
                if (!sa.Any(x => x.Section == "Empty Password" && x.Summary == p.Summary))
                    yield return $"{login}: an 'Empty Password' row for '{p.Summary}' the sysadmin run does not have (password_hash not read, F1b)";
            if (rows.Any(IsLpimConsider) && !sa.Any(IsLpimConsider))
                yield return $"{login}: a 'Locked Pages in Memory' 'Consider...' row the sysadmin run does not have (restart info not read, F2b)";
            if (rows.Any(x => x.Section == "Instant File Initialization is OFF") && !sa.Any(x => x.Section == "Instant File Initialization is OFF"))
                yield return $"{login}: an 'Instant File Initialization is OFF' row the sysadmin run does not have (restart info not read, F2b)";
            if (rows.Any(x => x.Section == "Could not run" && (x.Summary ?? "").StartsWith(ProcIoSkipPrefix, StringComparison.Ordinal)))
                foreach (var p in rows.Where(x => x.SectionId == "99" && (x.Section ?? "").StartsWith("Total PROC I/O per day:", StringComparison.Ordinal)
                    && (x.Section ?? "").EndsWith("GB/day", StringComparison.Ordinal)))
                    yield return $"{login}: '{p.Section}' beside a '{ProcIoSkipPrefix}' Could not run row (a figure nobody read, F3b)";
            if (rows.Any(x => x.Section == "Could not run" && (x.Summary ?? "").StartsWith(QueryStatsSkipPrefix, StringComparison.Ordinal)))
            {
                foreach (var p in rows.Where(x => x.SectionId == "2" && (x.Summary ?? "").StartsWith("Uptime:", StringComparison.Ordinal)))
                    yield return $"{login}: a cache-age bar row ('{p.Summary}') beside a 'Query stats capture' Could not run row (a cache age nobody read, F3d)";
                foreach (var p in rows.Where(x => x.SectionId == "99" && IsOldestCacheFigure(x.Section)))
                    yield return $"{login}: '{p.Section}' beside a 'Query stats capture' Could not run row (a cache age nobody read, F3d)";
            }
            foreach (var p in rows.Where(x => x.Section == "Interesting TempDB file count" && string.IsNullOrEmpty(x.Summary)))
                yield return $"{login}: an 'Interesting TempDB file count' row with an empty Summary (the counts were not read, F4)";
        }

        /// <summary>A section 99 'Oldest Cache: n...' row that prints a number ('Oldest Cache: not read' is the honest form).</summary>
        private static bool IsOldestCacheFigure(string? section)
        {
            const string Prefix = "Oldest Cache: ";
            return section is not null && section.StartsWith(Prefix, StringComparison.Ordinal)
                && section.Length > Prefix.Length && char.IsDigit(section[Prefix.Length]);
        }

        [LiveFact(InstanceVar)]
        public async Task A_run_as_each_low_privilege_rig_login_sends_the_client_no_error()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var cs = ConnectionString(instance);
            var ran = new List<string>();
            var failures = new List<string>();

            // The reference: ONE run as the connecting sysadmin login on the same instance (arming requires a sysadmin).
            var sa = await RunAsAsync(cs, null, ScreenArgs);
            Report("sysadmin (reference)", sa);
            sa.Error.Should().BeNull("the sysadmin reference run must complete, or no low-privilege row can be judged against it");
            sa.Rows.Should().NotBeEmpty("the sysadmin reference run returned no rows");

            foreach (var login in RigLogins)
            {
                var (exists, sysadmin) = await LoginStateAsync(cs, login);
                if (!exists) { _out.WriteLine($"SKIP {login}: no such login on {instance}"); continue; }
                if (sysadmin) { _out.WriteLine($"SKIP {login}: it is sysadmin, not a low-privilege shape"); continue; }

                var r = await RunAsAsync(cs, login, ScreenArgs);
                ran.Add(login);
                Report(login, r);
                if (r.Error is not null) { failures.Add($"{login}: SqlException {r.Error.Number}: {r.Error.Message}"); continue; }
                if (r.Rows.Count == 0) failures.Add($"{login}: the run returned no rows");
                if (R2Logins.Contains(login, StringComparer.Ordinal)) failures.AddRange(R2Offences(login, r.Rows));
                failures.AddRange(SkippedReadOffences(login, r.Rows, sa.Rows));
            }

            _out.WriteLine($"instance {instance}: ran as [{string.Join(", ", ran)}]");
            foreach (var f in failures) _out.WriteLine("OFFENDER: " + f);
            ran.Should().NotBeEmpty("no low-privilege rig login exists on this instance, so the run measured nothing");
            failures.Should().BeEmpty("a run by a login that is not sysadmin must send the client no error, return rows, "
                + "and never report a value it did not read");
        }

        [LiveFact(InstanceVar)]
        public async Task A_table_export_run_as_the_plain_login_sends_the_client_no_error()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var cs = ConnectionString(instance);
            const string login = "sqlt_plain";
            var (exists, sysadmin) = await LoginStateAsync(cs, login);
            exists.Should().BeTrue($"the rig login {login} must exist on {instance} for the TABLE run");
            sysadmin.Should().BeFalse($"{login} must not be sysadmin");

            var table = "sqlt_lpo_" + Guid.NewGuid().ToString("N")[..12];
            try
            {
                var r = await RunAsAsync(cs, login,
                    $"@Export = 'TABLE', @ExportDBName = N'tempdb', @ExportTableName = N'{table}', @PerfCounterSampleSeconds = 0, @TopIORankDBs = 0");
                Report(login + " (TABLE)", r);

                await using (var cn = new SqlConnection(cs))
                {
                    await cn.OpenAsync();
                    await using var probe = new SqlCommand(
                        $"IF OBJECT_ID(N'tempdb.dbo.{table}') IS NULL SELECT -1 ELSE EXEC (N'SELECT COUNT(*) FROM tempdb.dbo.{table}');", cn);
                    var n = Convert.ToInt32(await probe.ExecuteScalarAsync());
                    _out.WriteLine(n < 0 ? $"export table tempdb.dbo.{table} was not created" : $"export table tempdb.dbo.{table} holds {n} rows");
                }

                r.Error.Should().BeNull("a TABLE run by a login that is not sysadmin must send the client no error");
            }
            finally
            {
                await using var cn = new SqlConnection(cs);
                await cn.OpenAsync();
                await using var drop = new SqlCommand($"IF OBJECT_ID(N'tempdb.dbo.{table}') IS NOT NULL DROP TABLE tempdb.dbo.{table};", cn);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
