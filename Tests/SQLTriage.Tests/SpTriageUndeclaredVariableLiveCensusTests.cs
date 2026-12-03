/* In the name of God, the Merciful, the Compassionate */

#nullable enable

// I2-sp_triage, LIVE (lane bundle-client-reported-sqltriage-bugs, D2): no sp_triage path references an undeclared variable,
// a column that does not exist, or text that does not parse. ScriptDom cannot see inside sp_triage's dynamic SQL strings
// (the @CustomErrorText defect of 2026-10-16 lived in one), so no static census may claim this: this class RUNS the
// shipped script and reads what the server said. It fails on any message or "Could not run" row carrying error 137
// (undeclared variable), 102 (syntax), 207 (invalid column) or 4104 (an alias that does not bind), by number or by the engine's English text (sp_triage's
// CATCH blocks re-raise the text at severity 0, number 50000), and on any skipped "Check certificates" step.
//
// INVOCATION. Inert unless armed: set SQLTRIAGE_LIVE_INSTANCE to OLD2017 or NEW2022 reached with Windows authentication
// (e.g. lpc:.\NEW2022). It creates the script's procedure as a TEMPORARY procedure (#sp_triage_census) on its own
// unpooled connection and runs it with @Export = 'SCREEN' (a SCREEN run writes no export table and deletes nothing,
// sp_triage.sql:63) and @PerfCounterSampleSeconds = 0. Nothing is created in master; the temporary procedure goes when
// the connection closes. Known gap: a path the instance does not reach (a version, edition or AG branch) is not run.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SQLTriage.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace SQLTriage.Tests
{
    public sealed class SpTriageUndeclaredVariableLiveCensusTests
    {
        private const string InstanceVar = "SQLTRIAGE_LIVE_INSTANCE";
        private const string Header = "ALTER PROCEDURE [dbo].[sp_triage®]";
        private const string TempHeader = "CREATE PROCEDURE #sp_triage_census";

        private static readonly int[] Numbers = { 137, 102, 207, 4104 };
        private static readonly string[] Texts = { "Must declare the scalar variable", "Incorrect syntax near", "Invalid column name", "could not be bound" };
        private static readonly Regex NumberInSummary = new(@"^could not run: .*?, (137|102|207|4104), ", RegexOptions.CultureInvariant);

        private readonly ITestOutputHelper _out;
        public SpTriageUndeclaredVariableLiveCensusTests(ITestOutputHelper output) => _out = output;

        internal static string TempProcedureBatch()
        {
            var text = File.ReadAllText(Path.Combine(RawPassedScan.RepoRoot().FullName, "scripts", "SQLDBA.ORG.sp_triage.sql"));
            var batches = SqlGoBatchSplitter.Split(text).Where(b => b.Contains(Header, StringComparison.Ordinal)).ToList();
            batches.Should().ContainSingle("the procedure is one batch headed " + Header);
            var batch = batches[0];
            var at = batch.IndexOf(Header, StringComparison.Ordinal);
            batch.IndexOf(Header, at + 1, StringComparison.Ordinal).Should().Be(-1, "the header occurs once");
            return batch[..at] + TempHeader + batch[(at + Header.Length)..];
        }

        [Fact]
        public void The_temporary_procedure_is_built_from_the_shipped_script()
        {
            var batch = TempProcedureBatch();
            batch.Should().Contain(TempHeader).And.NotContain(Header);
            batch.Should().Contain("@CustomErrorText", "the certificates step this census guards is in the batch");
        }

        private const string ChecklistHeader = "sqldba_stpSecurity_Checklist from here";

        /// <summary>sp_triage's own test for the block: the table with its English columns, and MAX(evaldate) within 2 days.
        /// Dynamic, so a server without the table does not fail the read. Read-only.</summary>
        private static async Task<bool> ChecklistTableIsRecentAsync(string cs)
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using var cmd = new SqlCommand(@"
IF OBJECT_ID(N'master.dbo.stpSecurity_Checklist_Table') IS NOT NULL AND COL_LENGTH(N'master.dbo.stpSecurity_Checklist_Table', N'How to Fix') IS NOT NULL
    EXEC (N'SELECT CASE WHEN DATEADD(DAY,-2,GETDATE()) < MAX([evaldate]) THEN 1 ELSE 0 END FROM master.dbo.stpSecurity_Checklist_Table');
ELSE
    SELECT 0;", cn) { CommandTimeout = 30 };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }

        /// <summary>The version record, the sp_Blitz shape (D2): check mode fills the two OUTPUT parameters and returns no rows.
        /// On the temporary procedure, so nothing is created in master.</summary>
        [LiveFact(InstanceVar)]
        public async Task Version_check_mode_returns_the_version_and_runs_nothing()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using (var create = new SqlCommand(TempProcedureBatch(), cn) { CommandTimeout = 120 })
                await create.ExecuteNonQueryAsync();
            await using var run = new SqlCommand("EXEC #sp_triage_census @VersionCheckMode = 1, @Version = @v OUTPUT, @VersionDate = @d OUTPUT;", cn) { CommandTimeout = 30 };
            var v = run.Parameters.Add("@v", System.Data.SqlDbType.VarChar, 30);
            v.Direction = System.Data.ParameterDirection.Output;
            var d = run.Parameters.Add("@d", System.Data.SqlDbType.DateTime);
            d.Direction = System.Data.ParameterDirection.Output;
            var fieldCount = 0;
            await using (var rd = await run.ExecuteReaderAsync())
            {
                do { fieldCount += rd.FieldCount; } while (await rd.NextResultAsync());
            }
            _out.WriteLine($"version {v.Value}, date {d.Value}, result-set columns {fieldCount}");
            fieldCount.Should().Be(0, "check mode returns no result set");
            v.Value.Should().BeOfType<string>().Which.Should().NotBeNullOrWhiteSpace();
            d.Value.Should().BeOfType<DateTime>();
        }

        /// <summary>COLLATION (Adrian, 2026-11-02): aliases and catalog names follow the DATABASE's collation inside sp_triage's per-database
        /// dynamic SQL, so `s` and `S` are two names there. Window 60 found one such step on `.` (Index usage checks, Msg 4104). A database with
        /// a case-sensitive collation is created, the whole procedure runs, and no step may fail in it. It says nothing about a case-sensitive
        /// SERVER: variables and temp tables follow the server's collation. WHAT IT TOUCHES: _SQLT_TEST_spcs_token, dropped in finally.</summary>
        [LiveFact(InstanceVar)]
        public async Task No_step_fails_inside_a_case_sensitive_database()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;
            var db = "_SQLT_TEST_spcs_" + Guid.NewGuid().ToString("N")[..12];
            var couldNotRun = new List<string>();
            var rows = 0;
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            await using (var make = new SqlCommand($"CREATE DATABASE [{db}] COLLATE Latin1_General_100_CS_AS;", cn) { CommandTimeout = 120 })
                await make.ExecuteNonQueryAsync();
            try
            {
                await using (var create = new SqlCommand(TempProcedureBatch(), cn) { CommandTimeout = 120 })
                    await create.ExecuteNonQueryAsync();
                await using var run = new SqlCommand("EXEC #sp_triage_census @Export = 'SCREEN', @PerfCounterSampleSeconds = 0;", cn)
                    { CommandTimeout = 1800 };
                await using (var rd = await run.ExecuteReaderAsync())
                {
                    do
                    {
                        var names = Enumerable.Range(0, rd.FieldCount).Select(rd.GetName).ToList();
                        var section = names.FindIndex(n => string.Equals(n, "Section", StringComparison.OrdinalIgnoreCase));
                        var summary = names.FindIndex(n => string.Equals(n, "Summary", StringComparison.OrdinalIgnoreCase));
                        while (await rd.ReadAsync())
                        {
                            rows++;
                            if (section >= 0 && summary >= 0 && !rd.IsDBNull(section) && rd.GetValue(section)?.ToString() == "Could not run")
                                couldNotRun.Add(rd.IsDBNull(summary) ? "" : rd.GetValue(summary)?.ToString() ?? "");
                        }
                    } while (await rd.NextResultAsync());
                }
                foreach (var c in couldNotRun) _out.WriteLine("COULD NOT RUN: " + c);
                rows.Should().BeGreaterThan(0, "a run that returned nothing measured nothing");
                couldNotRun.Where(c => c.Contains(db, StringComparison.Ordinal)).Should().BeEmpty("no step may fail inside the case-sensitive database");
            }
            finally
            {
                SqlConnection.ClearAllPools();
                await using var drop = new SqlCommand($"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END", cn) { CommandTimeout = 120 };
                await drop.ExecuteNonQueryAsync();
            }
        }

        [LiveFact(InstanceVar)]
        public async Task A_run_raises_no_undeclared_variable_syntax_or_column_error_and_skips_no_certificate_step()
        {
            var instance = LiveFactAttribute.RequireArmed(InstanceVar);
            var cs = new SqlConnectionStringBuilder
            {
                DataSource = instance,
                InitialCatalog = "master",
                IntegratedSecurity = true,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectTimeout = 10,
                ApplicationName = "SQLTriage-live-test",
            }.ConnectionString;

            var messages = new List<(int Number, string Message)>();
            var couldNotRun = new List<string>();
            var rows = 0;
            var checklistRows = 0;
            await using (var cn = new SqlConnection(cs))
            {
                await cn.OpenAsync();
                await using (var create = new SqlCommand(TempProcedureBatch(), cn) { CommandTimeout = 120 })
                    await create.ExecuteNonQueryAsync();   // a compile error here throws: the script does not install

                cn.FireInfoMessageEventOnUserErrors = true;   // every error of the run is collected, none stops the read
                cn.InfoMessage += (_, e) => { lock (messages) foreach (SqlError err in e.Errors) messages.Add((err.Number, err.Message)); };
                await using var run = new SqlCommand("EXEC #sp_triage_census @Export = 'SCREEN', @PerfCounterSampleSeconds = 0;", cn)
                    { CommandTimeout = 1800 };
                await using var rd = await run.ExecuteReaderAsync();
                do
                {
                    var names = Enumerable.Range(0, rd.FieldCount).Select(rd.GetName).ToList();
                    var section = names.FindIndex(n => string.Equals(n, "Section", StringComparison.OrdinalIgnoreCase));
                    var summary = names.FindIndex(n => string.Equals(n, "Summary", StringComparison.OrdinalIgnoreCase));
                    while (await rd.ReadAsync())
                    {
                        rows++;
                        if (section >= 0 && !rd.IsDBNull(section) && rd.GetValue(section)?.ToString() is { } sectionName
                            && (sectionName == ChecklistHeader || sectionName.StartsWith("stpSecurity:", StringComparison.Ordinal)))
                            checklistRows++;
                        if (section >= 0 && summary >= 0 && !rd.IsDBNull(section) && rd.GetValue(section)?.ToString() == "Could not run")
                            couldNotRun.Add(rd.IsDBNull(summary) ? "" : rd.GetValue(summary)?.ToString() ?? "");
                    }
                } while (await rd.NextResultAsync());
            }

            _out.WriteLine($"instance {instance}: {rows} result rows, {messages.Count} messages, {couldNotRun.Count} Could not run rows");
            foreach (var c in couldNotRun) _out.WriteLine("COULD NOT RUN: " + c);

            var badMessages = messages
                .Where(m => Numbers.Contains(m.Number) || Texts.Any(t => m.Message.Contains(t, StringComparison.OrdinalIgnoreCase)))
                .Select(m => $"Msg {m.Number}: {m.Message}").ToList();
            var badRows = couldNotRun
                .Where(s => NumberInSummary.IsMatch(s) || Texts.Any(t => s.Contains(t, StringComparison.OrdinalIgnoreCase))
                    || s.StartsWith("could not run: Check certificates", StringComparison.Ordinal))
                .ToList();
            foreach (var b in badMessages.Concat(badRows)) _out.WriteLine("OFFENDER: " + b);

            // G4: the checklist block (SectionID 1001 and up) must have run when its table is there and recent. stpChecklist's
            // ExecutionOrder (4) puts it before sp_triage (99), so on a real run the table is minutes old.
            if (await ChecklistTableIsRecentAsync(cs))
                checklistRows.Should().BeGreaterThan(0, "the checklist table is recent, so its section must be in the output");
            else
                _out.WriteLine("checklist block not entered");
            _out.WriteLine($"checklist rows: {checklistRows}");

            rows.Should().BeGreaterThan(0, "a run that returned nothing measured nothing");
            badMessages.Should().BeEmpty("no sp_triage path may reference an undeclared variable or fail to parse or bind (137/102/207/4104)");
            badRows.Should().BeEmpty("no step may be skipped for 137/102/207/4104, and Check certificates must run");
        }
    }
}
